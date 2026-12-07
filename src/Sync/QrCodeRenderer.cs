using System.Text;
using System.Windows;
using System.Windows.Media;

namespace PaperTodo.Sync;

/// <summary>
/// Self-contained ISO/IEC 18004 QR Code encoder (Byte mode, Versions 1–10, EC Level L) with crisp
/// WPF <see cref="DrawingImage"/> rendering. Holds up to 271 UTF-8 bytes cleanly with zero external
/// NuGet dependencies — ideal for pairing URIs (~120–150 bytes).
/// </summary>
public static class QrCodeRenderer
{
    private readonly record struct VersionSpec(
        int Version,
        int TotalCodewords,
        int EcPerBlock,
        int Group1Blocks,
        int Group1DataPerBlock,
        int Group2Blocks,
        int Group2DataPerBlock,
        int[] AlignmentCenters);

    // ISO/IEC 18004 Table 9 for EC Level L, Versions 1..10
    private static readonly VersionSpec[] SpecsL =
    [
        new(1, 26, 7, 1, 19, 0, 0, []),
        new(2, 44, 10, 1, 34, 0, 0, [6, 18]),
        new(3, 70, 15, 1, 55, 0, 0, [6, 22]),
        new(4, 100, 20, 1, 80, 0, 0, [6, 26]),
        new(5, 134, 26, 1, 108, 0, 0, [6, 30]),
        new(6, 172, 18, 2, 68, 0, 0, [6, 34]),
        new(7, 196, 20, 2, 78, 0, 0, [6, 22, 38]),
        new(8, 242, 24, 2, 97, 0, 0, [6, 24, 42]),
        new(9, 292, 30, 2, 116, 0, 0, [6, 26, 46]),
        new(10, 346, 18, 2, 68, 2, 69, [6, 28, 50])
    ];

    // Precomputed 18-bit version info strings for Versions 7..10 (Golay(18,6))
    private static readonly int[] VersionInfoBits =
    [
        0, 0, 0, 0, 0, 0, 0,
        0x07C94, // v7
        0x085BC, // v8
        0x09A99, // v9
        0x0A4D3  // v10
    ];

    // Precomputed 15-bit format info for EC Level L (01) and masks 0..7 (with 0x5412 XOR mask applied)
    private static readonly int[] FormatInfoL =
    [
        0x77C4, 0x72F3, 0x7DAA, 0x789D, 0x662F, 0x6318, 0x6C41, 0x6976
    ];

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrCodeRenderer()
    {
        var x = 1;
        for (var i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0)
            {
                x ^= 0x11D;
            }
        }

        for (var i = 255; i < 512; i++)
        {
            GfExp[i] = GfExp[i - 255];
        }
    }

    public static bool[,] Encode(string text)
    {
        var data = Encoding.UTF8.GetBytes(text ?? "");
        VersionSpec? chosen = null;
        foreach (var spec in SpecsL)
        {
            var dataCapacityBytes = spec.Group1Blocks * spec.Group1DataPerBlock + spec.Group2Blocks * spec.Group2DataPerBlock;
            var countBits = spec.Version <= 9 ? 8 : 16;
            var requiredBits = 4 + countBits + data.Length * 8;
            if (requiredBits <= dataCapacityBytes * 8)
            {
                chosen = spec;
                break;
            }
        }

        if (chosen == null)
        {
            throw new ArgumentException("QR payload exceeds Version 10-L capacity (271 bytes).");
        }

        var specVal = chosen.Value;
        var codewords = BuildInterleavedCodewords(data, specVal);
        var size = specVal.Version * 4 + 17;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(modules, isFunction, specVal);
        PlaceDataBits(modules, isFunction, codewords);

        var bestMask = 0;
        var bestPenalty = int.MaxValue;
        bool[,]? bestMatrix = null;

        for (var mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])modules.Clone();
            ApplyMask(candidate, isFunction, mask);
            DrawFormatInfo(candidate, FormatInfoL[mask]);
            if (specVal.Version >= 7)
            {
                DrawVersionInfo(candidate, VersionInfoBits[specVal.Version]);
            }

            var penalty = ComputePenalty(candidate);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestMatrix = candidate;
            }
        }

        _ = bestMask;
        return bestMatrix!;
    }

    public static DrawingImage CreateQrImage(string text, Brush darkBrush, Brush lightBrush, int quietZoneModules = 3)
    {
        var matrix = Encode(text);
        var n = matrix.GetLength(0);
        var total = n + quietZoneModules * 2;

        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(lightBrush, null, new RectangleGeometry(new Rect(0, 0, total, total))));

        var streamGeom = new StreamGeometry();
        using (var ctx = streamGeom.Open())
        {
            for (var y = 0; y < n; y++)
            {
                for (var x = 0; x < n; x++)
                {
                    if (!matrix[y, x]) continue;
                    var px = x + quietZoneModules;
                    var py = y + quietZoneModules;
                    ctx.BeginFigure(new Point(px, py), isFilled: true, isClosed: true);
                    ctx.LineTo(new Point(px + 1, py), isStroked: false, isSmoothJoin: false);
                    ctx.LineTo(new Point(px + 1, py + 1), isStroked: false, isSmoothJoin: false);
                    ctx.LineTo(new Point(px, py + 1), isStroked: false, isSmoothJoin: false);
                }
            }
        }

        streamGeom.Freeze();
        group.Children.Add(new GeometryDrawing(darkBrush, null, streamGeom));
        group.Freeze();

        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    private static byte[] BuildInterleavedCodewords(byte[] data, VersionSpec spec)
    {
        var totalDataBytes = spec.Group1Blocks * spec.Group1DataPerBlock + spec.Group2Blocks * spec.Group2DataPerBlock;
        var bits = new List<bool>(totalDataBytes * 8);

        void AppendBits(int value, int count)
        {
            for (var i = count - 1; i >= 0; i--)
            {
                bits.Add(((value >> i) & 1) != 0);
            }
        }

        // Byte mode indicator = 0100
        AppendBits(0b0100, 4);
        AppendBits(data.Length, spec.Version <= 9 ? 8 : 16);
        foreach (var b in data) AppendBits(b, 8);

        // Terminator up to 4 zero bits
        var remaining = totalDataBytes * 8 - bits.Count;
        AppendBits(0, Math.Min(4, remaining));
        // Pad to byte boundary
        while (bits.Count % 8 != 0) bits.Add(false);

        var dataBytes = new List<byte>(totalDataBytes);
        for (var i = 0; i < bits.Count; i += 8)
        {
            byte val = 0;
            for (var b = 0; b < 8; b++)
            {
                val = (byte)((val << 1) | (bits[i + b] ? 1 : 0));
            }
            dataBytes.Add(val);
        }

        var padToggle = true;
        while (dataBytes.Count < totalDataBytes)
        {
            dataBytes.Add(padToggle ? (byte)0xEC : (byte)0x11);
            padToggle = !padToggle;
        }

        var dataBlocks = new List<byte[]>();
        var ecBlocks = new List<byte[]>();
        var gen = BuildRsGenerator(spec.EcPerBlock);
        var cursor = 0;

        for (var i = 0; i < spec.Group1Blocks; i++)
        {
            var blk = dataBytes.GetRange(cursor, spec.Group1DataPerBlock).ToArray();
            cursor += spec.Group1DataPerBlock;
            dataBlocks.Add(blk);
            ecBlocks.Add(ComputeRsRemainder(blk, gen));
        }

        for (var i = 0; i < spec.Group2Blocks; i++)
        {
            var blk = dataBytes.GetRange(cursor, spec.Group2DataPerBlock).ToArray();
            cursor += spec.Group2DataPerBlock;
            dataBlocks.Add(blk);
            ecBlocks.Add(ComputeRsRemainder(blk, gen));
        }

        var result = new List<byte>(spec.TotalCodewords);
        var maxDataLen = Math.Max(spec.Group1DataPerBlock, spec.Group2DataPerBlock);
        for (var i = 0; i < maxDataLen; i++)
        {
            foreach (var blk in dataBlocks)
            {
                if (i < blk.Length) result.Add(blk[i]);
            }
        }

        for (var i = 0; i < spec.EcPerBlock; i++)
        {
            foreach (var ec in ecBlocks)
            {
                result.Add(ec[i]);
            }
        }

        return result.ToArray();
    }

    private static byte[] BuildRsGenerator(int degree)
    {
        var poly = new byte[] { 1 };
        for (var i = 0; i < degree; i++)
        {
            var next = new byte[poly.Length + 1];
            var factor = GfExp[i];
            for (var j = 0; j < poly.Length; j++)
            {
                next[j] ^= poly[j];
                next[j + 1] ^= GfMul(poly[j], factor);
            }
            poly = next;
        }
        return poly;
    }

    private static byte[] ComputeRsRemainder(byte[] data, byte[] gen)
    {
        var ecLen = gen.Length - 1;
        var rem = new byte[ecLen];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, ecLen - 1);
            rem[ecLen - 1] = 0;
            if (factor != 0)
            {
                for (var j = 0; j < ecLen; j++)
                {
                    rem[j] ^= GfMul(gen[j + 1], factor);
                }
            }
        }
        return rem;
    }

    private static byte GfMul(byte a, byte b) => (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

    private static void DrawFunctionPatterns(bool[,] m, bool[,] fn, VersionSpec spec)
    {
        var n = m.GetLength(0);

        void SetFn(int x, int y, bool dark)
        {
            if (x < 0 || y < 0 || x >= n || y >= n) return;
            m[y, x] = dark;
            fn[y, x] = true;
        }

        void DrawFinder(int ox, int oy)
        {
            for (var dy = -1; dy <= 7; dy++)
            {
                for (var dx = -1; dx <= 7; dx++)
                {
                    var x = ox + dx;
                    var y = oy + dy;
                    if (x < 0 || y < 0 || x >= n || y >= n) continue;
                    var inOuter = dx is >= 0 and <= 6 && dy is >= 0 and <= 6;
                    var onBorder = dx is 0 or 6 || dy is 0 or 6;
                    var inCore = dx is >= 2 and <= 4 && dy is >= 2 and <= 4;
                    SetFn(x, y, inOuter && (onBorder || inCore));
                }
            }
        }

        DrawFinder(0, 0);
        DrawFinder(n - 7, 0);
        DrawFinder(0, n - 7);

        // Timing patterns
        for (var i = 8; i < n - 8; i++)
        {
            var dark = i % 2 == 0;
            SetFn(i, 6, dark);
            SetFn(6, i, dark);
        }

        // Alignment patterns
        var centers = spec.AlignmentCenters;
        for (var i = 0; i < centers.Length; i++)
        {
            for (var j = 0; j < centers.Length; j++)
            {
                if ((i == 0 && j == 0) ||
                    (i == 0 && j == centers.Length - 1) ||
                    (i == centers.Length - 1 && j == 0))
                {
                    continue;
                }

                var cx = centers[i];
                var cy = centers[j];
                for (var dy = -2; dy <= 2; dy++)
                {
                    for (var dx = -2; dx <= 2; dx++)
                    {
                        var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        SetFn(cx + dx, cy + dy, dist != 1);
                    }
                }
            }
        }

        // Dark module
        SetFn(8, n - 8, true);

        // Reserve format info areas
        for (var i = 0; i <= 8; i++)
        {
            if (i != 6)
            {
                fn[8, i] = true;
                fn[i, 8] = true;
            }
        }
        for (var i = n - 8; i < n; i++)
        {
            fn[8, i] = true;
            fn[i, 8] = true;
        }

        // Reserve version info areas (v7+)
        if (spec.Version >= 7)
        {
            for (var i = 0; i < 6; i++)
            {
                for (var j = 0; j < 3; j++)
                {
                    fn[i, n - 11 + j] = true;
                    fn[n - 11 + j, i] = true;
                }
            }
        }
    }

    private static void PlaceDataBits(bool[,] m, bool[,] fn, byte[] codewords)
    {
        var n = m.GetLength(0);
        var bitIdx = 0;
        var totalBits = codewords.Length * 8;
        var upward = true;

        for (var right = n - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (var step = 0; step < n; step++)
            {
                var y = upward ? (n - 1 - step) : step;
                for (var colOffset = 0; colOffset < 2; colOffset++)
                {
                    var x = right - colOffset;
                    if (fn[y, x]) continue;
                    var dark = false;
                    if (bitIdx < totalBits)
                    {
                        dark = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        bitIdx++;
                    }
                    m[y, x] = dark;
                }
            }

            upward = !upward;
        }
    }

    private static void ApplyMask(bool[,] m, bool[,] fn, int mask)
    {
        var n = m.GetLength(0);
        for (var y = 0; y < n; y++)
        {
            for (var x = 0; x < n; x++)
            {
                if (fn[y, x]) continue;
                var flip = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => ((y / 2) + (x / 3)) % 2 == 0,
                    5 => ((x * y) % 2) + ((x * y) % 3) == 0,
                    6 => ((((x * y) % 2) + ((x * y) % 3)) % 2) == 0,
                    _ => ((((x + y) % 2) + ((x * y) % 3)) % 2) == 0
                };
                if (flip) m[y, x] = !m[y, x];
            }
        }
    }

    private static void DrawFormatInfo(bool[,] m, int bits)
    {
        var n = m.GetLength(0);
        bool Bit(int idx) => ((bits >> idx) & 1) != 0;

        // Top-left horizontal & vertical
        for (var i = 0; i <= 5; i++) m[8, i] = Bit(14 - i);
        m[8, 7] = Bit(8);
        m[8, 8] = Bit(7);
        m[7, 8] = Bit(6);
        for (var i = 0; i <= 5; i++) m[5 - i, 8] = Bit(5 - i);

        // Bottom-left vertical & top-right horizontal
        for (var i = 0; i <= 6; i++) m[n - 1 - i, 8] = Bit(14 - i);
        for (var i = 0; i <= 7; i++) m[8, n - 8 + i] = Bit(7 - i);
    }

    private static void DrawVersionInfo(bool[,] m, int bits)
    {
        var n = m.GetLength(0);
        for (var i = 0; i < 18; i++)
        {
            var dark = ((bits >> i) & 1) != 0;
            var r = i / 3;
            var c = n - 11 + (i % 3);
            m[r, c] = dark;
            m[c, r] = dark;
        }
    }

    private static int ComputePenalty(bool[,] m)
    {
        var n = m.GetLength(0);
        var penalty = 0;

        // Rule 1: runs of >= 5 same-color modules
        for (var y = 0; y < n; y++)
        {
            var run = 1;
            for (var x = 1; x < n; x++)
            {
                if (m[y, x] == m[y, x - 1])
                {
                    run++;
                }
                else
                {
                    if (run >= 5) penalty += 3 + (run - 5);
                    run = 1;
                }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }

        for (var x = 0; x < n; x++)
        {
            var run = 1;
            for (var y = 1; y < n; y++)
            {
                if (m[y, x] == m[y - 1, x])
                {
                    run++;
                }
                else
                {
                    if (run >= 5) penalty += 3 + (run - 5);
                    run = 1;
                }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }

        // Rule 2: 2x2 blocks
        for (var y = 0; y < n - 1; y++)
        {
            for (var x = 0; x < n - 1; x++)
            {
                var c = m[y, x];
                if (m[y, x + 1] == c && m[y + 1, x] == c && m[y + 1, x + 1] == c)
                {
                    penalty += 3;
                }
            }
        }

        // Rule 4: dark ratio balance
        var darkCount = 0;
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
                if (m[y, x]) darkCount++;
        var percent = darkCount * 100 / (n * n);
        penalty += Math.Abs(percent - 50) / 5 * 10;

        return penalty;
    }
}
