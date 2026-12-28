using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;

namespace SistemaVentasPos
{
    /// <summary>
    /// Codificador QR ISO/IEC 18004 puro en C# 5 (.NET 4.0) sin dependencias externas.
    /// Soporta modo Byte (UTF-8), versiones 1 a 20, corrección de errores M (15%) con respaldo L (7%).
    /// Apto para URLs legales de comprobantes ARCA (RG 4892) en impresoras térmicas de 58mm y 80mm.
    /// </summary>
    public static class QrCodeEncoder
    {
        public enum EccLevel
        {
            Low = 0,    // Format indicator 01
            Medium = 1  // Format indicator 00
        }

        // Tablas oficiales ISO/IEC 18004 para versiones 1..20
        // [version] = { totalCodewords, ecPerBlock_L, blocks_L, ecPerBlock_M, blocks_M }
        private static readonly int[,] VersionTable = new int[,]
        {
            // v0 (unused)
            { 0, 0, 0, 0, 0 },
            // v1..v20
            { 26,   7,  1, 10,  1 }, // 1
            { 44,  10,  1, 16,  1 }, // 2
            { 70,  15,  1, 26,  1 }, // 3
            { 100, 20,  1, 18,  2 }, // 4
            { 134, 26,  1, 24,  2 }, // 5
            { 172, 18,  2, 16,  4 }, // 6
            { 196, 20,  2, 18,  4 }, // 7
            { 242, 24,  2, 22,  4 }, // 8
            { 292, 30,  2, 22,  5 }, // 9
            { 346, 18,  4, 26,  5 }, // 10
            { 404, 20,  4, 30,  5 }, // 11
            { 466, 24,  4, 22,  8 }, // 12
            { 532, 26,  4, 22,  9 }, // 13
            { 581, 30,  4, 24,  9 }, // 14
            { 655, 22,  6, 24, 10 }, // 15
            { 733, 24,  6, 28, 10 }, // 16
            { 815, 28,  6, 28, 11 }, // 17
            { 901, 30,  6, 26, 13 }, // 18
            { 991, 28,  7, 26, 14 }, // 19
            { 1085,28,  8, 26, 16 }  // 20
        };

        private static readonly int[][] AlignmentCoords = new int[][]
        {
            new int[0],                      // 0
            new int[0],                      // 1
            new int[] { 6, 18 },             // 2
            new int[] { 6, 22 },             // 3
            new int[] { 6, 26 },             // 4
            new int[] { 6, 30 },             // 5
            new int[] { 6, 34 },             // 6
            new int[] { 6, 22, 38 },         // 7
            new int[] { 6, 24, 42 },         // 8
            new int[] { 6, 26, 46 },         // 9
            new int[] { 6, 28, 50 },         // 10
            new int[] { 6, 30, 54 },         // 11
            new int[] { 6, 32, 58 },         // 12
            new int[] { 6, 34, 62 },         // 13
            new int[] { 6, 26, 46, 66 },     // 14
            new int[] { 6, 26, 48, 70 },     // 15
            new int[] { 6, 26, 50, 74 },     // 16
            new int[] { 6, 30, 54, 78 },     // 17
            new int[] { 6, 30, 56, 82 },     // 18
            new int[] { 6, 30, 58, 86 },     // 19
            new int[] { 6, 34, 62, 90 }      // 20
        };

        public static bool[,] Encode(string text, EccLevel preferredEcc)
        {
            if (text == null) text = "";
            byte[] payload = Encoding.UTF8.GetBytes(text);

            EccLevel ecc = preferredEcc;
            int version = FindMinVersion(payload.Length, ecc);
            if (version < 0 && ecc == EccLevel.Medium)
            {
                ecc = EccLevel.Low;
                version = FindMinVersion(payload.Length, ecc);
            }
            if (version < 0)
            {
                throw new ArgumentException("Texto demasiado largo para QR (máx. versión 20).");
            }

            int totalCw = VersionTable[version, 0];
            int ecPerBlock = (ecc == EccLevel.Medium) ? VersionTable[version, 3] : VersionTable[version, 1];
            int numBlocks = (ecc == EccLevel.Medium) ? VersionTable[version, 4] : VersionTable[version, 2];
            int dataCwTotal = totalCw - (ecPerBlock * numBlocks);

            // 1. Construir flujo de bits de datos (modo Byte = 0100)
            var bits = new List<bool>(dataCwTotal * 8);
            AppendBits(bits, 0x4, 4); // Byte mode
            int countBits = (version <= 9) ? 8 : 16;
            AppendBits(bits, payload.Length, countBits);
            for (int i = 0; i < payload.Length; i++)
                AppendBits(bits, payload[i], 8);

            // Terminator (hasta 4 ceros)
            int maxBits = dataCwTotal * 8;
            int termLen = Math.Min(4, maxBits - bits.Count);
            AppendBits(bits, 0, termLen);

            // Alinear a múltiplo de 8
            while ((bits.Count % 8) != 0) bits.Add(false);

            // Relleno alternado 0xEC, 0x11
            int padToggle = 0;
            while (bits.Count < maxBits)
            {
                AppendBits(bits, (padToggle % 2 == 0) ? 0xEC : 0x11, 8);
                padToggle++;
            }

            byte[] dataBytes = new byte[dataCwTotal];
            for (int i = 0; i < dataCwTotal; i++)
            {
                int b = 0;
                for (int j = 0; j < 8; j++)
                    b = (b << 1) | (bits[i * 8 + j] ? 1 : 0);
                dataBytes[i] = (byte)b;
            }

            // 2. Dividir en bloques y calcular Reed-Solomon + entrelazado
            byte[] allCodewords = AddEccAndInterleave(dataBytes, totalCw, ecPerBlock, numBlocks);

            // 3. Construir matriz base con patrones de función
            int size = version * 4 + 17;
            bool[,] isFunc = new bool[size, size];
            bool[,] modules = new bool[size, size];
            DrawFunctionPatterns(modules, isFunc, version, size);

            // 4. Colocar bits de datos/ECC en zigzag
            DrawCodewords(modules, isFunc, allCodewords, size);

            // 5. Evaluar las 8 máscaras y elegir la de menor penalización ISO
            int bestMask = 0;
            int bestPenalty = int.MaxValue;
            bool[,] bestMatrix = null;

            for (int mask = 0; mask < 8; mask++)
            {
                bool[,] trial = (bool[,])modules.Clone();
                ApplyMask(trial, isFunc, mask, size);
                DrawFormatBits(trial, ecc, mask, size);
                int pen = ComputePenaltyScore(trial, size);
                if (pen < bestPenalty)
                {
                    bestPenalty = pen;
                    bestMask = mask;
                    bestMatrix = trial;
                }
            }

            // Reafirmar bits de versión (v >= 7) por claridad
            if (version >= 7) DrawVersionBits(bestMatrix, version, size);
            return bestMatrix;
        }

        public static Bitmap RenderToBitmap(string text, int pixelsPerModule, int quietZone)
        {
            bool[,] matrix = Encode(text, EccLevel.Medium);
            int n = matrix.GetLength(0);
            int totalModules = n + quietZone * 2;
            int px = Math.Max(1, pixelsPerModule);
            int bmpSize = totalModules * px;
            Bitmap bmp = new Bitmap(bmpSize, bmpSize, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.Clear(Color.White);
                for (int y = 0; y < n; y++)
                {
                    for (int x = 0; x < n; x++)
                    {
                        if (matrix[y, x])
                        {
                            g.FillRectangle(Brushes.Black, (x + quietZone) * px, (y + quietZone) * px, px, px);
                        }
                    }
                }
            }
            return bmp;
        }

        public static void DrawOnGraphics(Graphics g, string text, float x, float y, float targetSize)
        {
            if (g == null || string.IsNullOrEmpty(text)) return;
            bool[,] matrix = Encode(text, EccLevel.Medium);
            int n = matrix.GetLength(0);
            int quiet = 2;
            int totalMods = n + quiet * 2;
            float cell = targetSize / totalMods;

            var prevSmooth = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.None;
            g.FillRectangle(Brushes.White, x, y, targetSize, targetSize);
            // Dibujar cada módulo con un mínimo solape de 0.08 para evitar líneas blancas subpíxel al imprimir
            float overlap = 0.08f;
            for (int r = 0; r < n; r++)
            {
                float ry = y + (r + quiet) * cell;
                int c = 0;
                while (c < n)
                {
                    if (!matrix[r, c]) { c++; continue; }
                    int runStart = c;
                    while (c < n && matrix[r, c]) c++;
                    float rx = x + (runStart + quiet) * cell;
                    float rw = (c - runStart) * cell + overlap;
                    g.FillRectangle(Brushes.Black, rx, ry, rw, cell + overlap);
                }
            }
            g.SmoothingMode = prevSmooth;
        }

        private static int FindMinVersion(int byteLen, EccLevel ecc)
        {
            for (int v = 1; v <= 20; v++)
            {
                int totalCw = VersionTable[v, 0];
                int ecPerBlock = (ecc == EccLevel.Medium) ? VersionTable[v, 3] : VersionTable[v, 1];
                int numBlocks = (ecc == EccLevel.Medium) ? VersionTable[v, 4] : VersionTable[v, 2];
                int dataCw = totalCw - (ecPerBlock * numBlocks);
                int headerBits = 4 + (v <= 9 ? 8 : 16);
                int maxBytes = (dataCw * 8 - headerBits) / 8;
                if (byteLen <= maxBytes) return v;
            }
            return -1;
        }

        private static void AppendBits(List<bool> bits, int val, int len)
        {
            for (int i = len - 1; i >= 0; i--)
                bits.Add(((val >> i) & 1) != 0);
        }

        private static byte[] AddEccAndInterleave(byte[] data, int totalCw, int ecPerBlock, int numBlocks)
        {
            int numShortBlocks = numBlocks - (totalCw % numBlocks);
            int shortBlockTotalLen = totalCw / numBlocks;
            int shortDataLen = shortBlockTotalLen - ecPerBlock;
            int longDataLen = shortDataLen + 1;

            byte[] rsDiv = ComputeReedSolomonDivisor(ecPerBlock);
            var dataBlocks = new byte[numBlocks][];
            var eccBlocks = new byte[numBlocks][];

            int offset = 0;
            for (int i = 0; i < numBlocks; i++)
            {
                int dLen = (i < numShortBlocks) ? shortDataLen : longDataLen;
                byte[] blk = new byte[dLen];
                Array.Copy(data, offset, blk, 0, dLen);
                offset += dLen;
                dataBlocks[i] = blk;
                eccBlocks[i] = ComputeReedSolomonRemainder(blk, rsDiv);
            }

            var result = new byte[totalCw];
            int idx = 0;
            int maxDataLen = (numShortBlocks == numBlocks) ? shortDataLen : longDataLen;
            for (int col = 0; col < maxDataLen; col++)
            {
                for (int b = 0; b < numBlocks; b++)
                {
                    if (col < dataBlocks[b].Length)
                        result[idx++] = dataBlocks[b][col];
                }
            }
            for (int col = 0; col < ecPerBlock; col++)
            {
                for (int b = 0; b < numBlocks; b++)
                    result[idx++] = eccBlocks[b][col];
            }
            return result;
        }

        private static byte[] ComputeReedSolomonDivisor(int degree)
        {
            byte[] res = new byte[degree];
            res[degree - 1] = 1;
            byte root = 1;
            for (int i = 0; i < degree; i++)
            {
                for (int j = 0; j < degree; j++)
                {
                    res[j] = GfMultiply(res[j], root);
                    if (j + 1 < degree) res[j] ^= res[j + 1];
                }
                root = GfMultiply(root, 0x02);
            }
            return res;
        }

        private static byte[] ComputeReedSolomonRemainder(byte[] data, byte[] divisor)
        {
            int deg = divisor.Length;
            byte[] rem = new byte[deg];
            for (int i = 0; i < data.Length; i++)
            {
                byte factor = (byte)(data[i] ^ rem[0]);
                Array.Copy(rem, 1, rem, 0, deg - 1);
                rem[deg - 1] = 0;
                for (int j = 0; j < deg; j++)
                    rem[j] ^= GfMultiply(divisor[j], factor);
            }
            return rem;
        }

        private static byte GfMultiply(byte x, byte y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        private static void SetFunctionModule(bool[,] modules, bool[,] isFunc, int x, int y, bool dark)
        {
            modules[y, x] = dark;
            isFunc[y, x] = true;
        }

        private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunc, int version, int size)
        {
            // Timing patterns
            for (int i = 0; i < size; i++)
            {
                SetFunctionModule(modules, isFunc, 6, i, (i % 2) == 0);
                SetFunctionModule(modules, isFunc, i, 6, (i % 2) == 0);
            }

            // 3 Finder patterns + separators
            DrawFinderPattern(modules, isFunc, 3, 3, size);
            DrawFinderPattern(modules, isFunc, size - 4, 3, size);
            DrawFinderPattern(modules, isFunc, 3, size - 4, size);

            // Alignment patterns
            int[] alignPos = AlignmentCoords[version];
            for (int i = 0; i < alignPos.Length; i++)
            {
                for (int j = 0; j < alignPos.Length; j++)
                {
                    if ((i == 0 && j == 0) ||
                        (i == 0 && j == alignPos.Length - 1) ||
                        (i == alignPos.Length - 1 && j == 0))
                        continue;
                    DrawAlignmentPattern(modules, isFunc, alignPos[i], alignPos[j]);
                }
            }

            // Reserve Format Info areas (filled later per mask)
            for (int i = 0; i <= 5; i++) SetFunctionModule(modules, isFunc, 8, i, false);
            SetFunctionModule(modules, isFunc, 8, 7, false);
            SetFunctionModule(modules, isFunc, 8, 8, false);
            SetFunctionModule(modules, isFunc, 7, 8, false);
            for (int i = 9; i < 15; i++) SetFunctionModule(modules, isFunc, 14 - i, 8, false);
            for (int i = 0; i < 8; i++) SetFunctionModule(modules, isFunc, size - 1 - i, 8, false);
            for (int i = 8; i < 15; i++) SetFunctionModule(modules, isFunc, 8, size - 15 + i, false);
            // Dark module
            SetFunctionModule(modules, isFunc, 8, size - 8, true);

            // Reserve & draw Version Info (v >= 7)
            if (version >= 7)
            {
                DrawVersionBits(modules, version, size);
                for (int i = 0; i < 18; i++)
                {
                    int a = size - 11 + (i % 3);
                    int b = i / 3;
                    isFunc[b, a] = true;
                    isFunc[a, b] = true;
                }
            }
        }

        private static void DrawFinderPattern(bool[,] modules, bool[,] isFunc, int cx, int cy, int size)
        {
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx;
                    int y = cy + dy;
                    if (x < 0 || x >= size || y < 0 || y >= size) continue;
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    bool dark = (dist != 2 && dist != 4);
                    SetFunctionModule(modules, isFunc, x, y, dark);
                }
            }
        }

        private static void DrawAlignmentPattern(bool[,] modules, bool[,] isFunc, int cx, int cy)
        {
            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunctionModule(modules, isFunc, cx + dx, cy + dy, dist != 1);
                }
            }
        }

        private static void DrawFormatBits(bool[,] modules, EccLevel ecc, int mask, int size)
        {
            int eccBits = (ecc == EccLevel.Low) ? 1 : 0; // L=01, M=00
            int data = (eccBits << 3) | mask;
            int rem = data;
            for (int i = 0; i < 10; i++)
                rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            int bits = ((data << 10) | rem) ^ 0x5412;

            for (int i = 0; i <= 5; i++) modules[i, 8] = GetBit(bits, i);
            modules[7, 8] = GetBit(bits, 6);
            modules[8, 8] = GetBit(bits, 7);
            modules[8, 7] = GetBit(bits, 8);
            for (int i = 9; i < 15; i++) modules[8, 14 - i] = GetBit(bits, i);

            for (int i = 0; i < 8; i++) modules[8, size - 1 - i] = GetBit(bits, i);
            for (int i = 8; i < 15; i++) modules[size - 15 + i, 8] = GetBit(bits, i);
            modules[size - 8, 8] = true;
        }

        private static void DrawVersionBits(bool[,] modules, int version, int size)
        {
            int rem = version;
            for (int i = 0; i < 12; i++)
                rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            int bits = (version << 12) | rem;
            for (int i = 0; i < 18; i++)
            {
                bool bit = GetBit(bits, i);
                int a = size - 11 + (i % 3);
                int b = i / 3;
                modules[b, a] = bit;
                modules[a, b] = bit;
            }
        }

        private static bool GetBit(int val, int idx)
        {
            return ((val >> idx) & 1) != 0;
        }

        private static void DrawCodewords(bool[,] modules, bool[,] isFunc, byte[] data, int size)
        {
            int bitIdx = 0;
            int totalBits = data.Length * 8;
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int vert = 0; vert < size; vert++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int y = upward ? (size - 1 - vert) : vert;
                        if (!isFunc[y, x] && bitIdx < totalBits)
                        {
                            modules[y, x] = ((data[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                            bitIdx++;
                        }
                    }
                }
            }
        }

        private static void ApplyMask(bool[,] modules, bool[,] isFunc, int mask, int size)
        {
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    if (isFunc[y, x]) continue;
                    bool inv = false;
                    switch (mask)
                    {
                        case 0: inv = ((x + y) % 2) == 0; break;
                        case 1: inv = (y % 2) == 0; break;
                        case 2: inv = (x % 3) == 0; break;
                        case 3: inv = ((x + y) % 3) == 0; break;
                        case 4: inv = ((x / 3 + y / 2) % 2) == 0; break;
                        case 5: inv = ((x * y) % 2 + (x * y) % 3) == 0; break;
                        case 6: inv = (((x * y) % 2 + (x * y) % 3) % 2) == 0; break;
                        case 7: inv = (((x + y) % 2 + (x * y) % 3) % 2) == 0; break;
                    }
                    if (inv) modules[y, x] = !modules[y, x];
                }
            }
        }

        private static int ComputePenaltyScore(bool[,] m, int size)
        {
            int score = 0;

            // Rule 1: 5+ consecutive same-color modules in row/col
            for (int y = 0; y < size; y++)
            {
                bool runColor = m[y, 0];
                int runLen = 1;
                for (int x = 1; x < size; x++)
                {
                    if (m[y, x] == runColor)
                    {
                        runLen++;
                        if (runLen == 5) score += 3;
                        else if (runLen > 5) score += 1;
                    }
                    else
                    {
                        runColor = m[y, x];
                        runLen = 1;
                    }
                }
            }
            for (int x = 0; x < size; x++)
            {
                bool runColor = m[0, x];
                int runLen = 1;
                for (int y = 1; y < size; y++)
                {
                    if (m[y, x] == runColor)
                    {
                        runLen++;
                        if (runLen == 5) score += 3;
                        else if (runLen > 5) score += 1;
                    }
                    else
                    {
                        runColor = m[y, x];
                        runLen = 1;
                    }
                }
            }

            // Rule 2: 2x2 blocks of same color
            for (int y = 0; y < size - 1; y++)
            {
                for (int x = 0; x < size - 1; x++)
                {
                    bool c = m[y, x];
                    if (c == m[y, x + 1] && c == m[y + 1, x] && c == m[y + 1, x + 1])
                        score += 3;
                }
            }

            // Rule 3: finder-like pattern 1:1:3:1:1 with 4 light on either side
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x <= size - 11; x++)
                {
                    if (MatchesFinderLikeRow(m, y, x)) score += 40;
                }
            }
            for (int x = 0; x < size; x++)
            {
                for (int y = 0; y <= size - 11; y++)
                {
                    if (MatchesFinderLikeCol(m, x, y)) score += 40;
                }
            }

            // Rule 4: dark/light balance
            int dark = 0;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    if (m[y, x]) dark++;
            int total = size * size;
            int k = Math.Abs(dark * 20 - total * 10) / total;
            score += k * 10;

            return score;
        }

        private static bool MatchesFinderLikeRow(bool[,] m, int y, int x)
        {
            // 10111010000 or 00001011101
            bool p1 = m[y, x] && !m[y, x + 1] && m[y, x + 2] && m[y, x + 3] && m[y, x + 4] && !m[y, x + 5] && m[y, x + 6]
                && !m[y, x + 7] && !m[y, x + 8] && !m[y, x + 9] && !m[y, x + 10];
            bool p2 = !m[y, x] && !m[y, x + 1] && !m[y, x + 2] && !m[y, x + 3] && m[y, x + 4] && !m[y, x + 5] && m[y, x + 6]
                && m[y, x + 7] && m[y, x + 8] && !m[y, x + 9] && m[y, x + 10];
            return p1 || p2;
        }

        private static bool MatchesFinderLikeCol(bool[,] m, int x, int y)
        {
            bool p1 = m[y, x] && !m[y + 1, x] && m[y + 2, x] && m[y + 3, x] && m[y + 4, x] && !m[y + 5, x] && m[y + 6, x]
                && !m[y + 7, x] && !m[y + 8, x] && !m[y + 9, x] && !m[y + 10, x];
            bool p2 = !m[y, x] && !m[y + 1, x] && !m[y + 2, x] && !m[y + 3, x] && m[y + 4, x] && !m[y + 5, x] && m[y + 6, x]
                && m[y + 7, x] && m[y + 8, x] && !m[y + 9, x] && m[y + 10, x];
            return p1 || p2;
        }
    }
}
