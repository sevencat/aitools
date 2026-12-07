using System.IO.Compression;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;

namespace CodeBuddyDesk;

/// <summary>
/// 生成窗口/任务栏图标：CodeBuddy IDE 的官方标识，右下角叠一个「远程」徽标。
///
/// 做法是把官方 <c>code.ico</c> 里最大的一帧读出来（自己解析 ICO，PNG 帧交给 Avalonia 解码），
/// 放大成 512 见方的母版，再画徽标，最后按 ICO 需要的各档尺寸做面积重采样并编码。
/// 不引第三方图像库，也不用 System.Drawing —— 只靠 BCL 的 ZLibStream 自己写 PNG/ICO。
/// </summary>
public static class IconBuilder
{
    /// <summary>母版边长：够画徽标，也够还原 256。</summary>
    private const int Master = 512;

    /// <summary>写进 ICO 的尺寸（ICO 里 256 记作 0）。</summary>
    private static readonly int[] Sizes = [16, 24, 32, 48, 64, 128, 256];

    // 徽标配色：绿色底 + 白色电波，表示「已连线可远程访问」。
    private static readonly (byte R, byte G, byte B) BadgeColor = (0x10, 0xB9, 0x81);

    /// <summary>
    /// 从 <paramref name="sourceIco"/> 取最大帧，合成徽标，写出多尺寸 ICO。
    /// </summary>
    public static string Build(string sourceIco, string outputIco)
    {
        var master = LoadMaster(sourceIco);
        DrawRemoteBadge(master);

        var frames = new List<(int Size, byte[] Bgra)>();

        foreach (var size in Sizes)
        {
            frames.Add((size, Resample(master, Master, size)));
        }

        File.WriteAllBytes(outputIco, EncodeIco(frames));
        return outputIco;
    }

    /// <summary>读出源图标的最大一帧，放大到 <see cref="Master"/> 见方（BGRA）。</summary>
    private static byte[] LoadMaster(string sourceIco)
    {
        var (side, pixels) = LargestFrame(File.ReadAllBytes(sourceIco));

        if (pixels.Length == 0) throw new InvalidOperationException($"读不出 {sourceIco} 里的任何帧。");

        return Resample(pixels, side, Master);
    }

    /// <summary>
    /// 右下角画一个徽标：白色分隔环 + 绿色圆底 + 白色电波（中心点 + 两道同心弧）。
    /// 电波朝右上张开（与「信号/广播」的习惯方向一致），圆心左下方留出圆点。
    /// 全部按 3×3 超采样算覆盖率，缩到 16 也不会糊成一团。
    /// </summary>
    private static void DrawRemoteBadge(byte[] pixels)
    {
        const double center = 0.700 * Master;    // 圆心：整个徽标（含白环）都落在圆角方块内
        const double radius = 0.160 * Master;    // 绿色圆底半径
        const double ringWidth = 0.070 * Master; // 白色分隔环宽度

        var outer = radius + ringWidth;
        var left = (int)Math.Floor(center - outer) - 1;
        var right = (int)Math.Ceiling(center + outer) + 1;

        var dotRadius = 0.26 * radius;
        double[] arcRadii = [0.55 * radius, 0.86 * radius];
        var arcWidth = 0.17 * radius;

        // 弧覆盖的角度：屏幕上 270° 是正上方、0° 是正右方，取 272°~358° 即右上象限。
        const double arcStart = 272;
        const double arcEnd = 358;

        const int samples = 3;
        var step = 1.0 / samples;
        var total = samples * samples;

        for (var y = Math.Max(0, left); y < Math.Min(Master, right + 1); y++)
        {
            for (var x = Math.Max(0, left); x < Math.Min(Master, right + 1); x++)
            {
                double ring = 0, disc = 0, glyph = 0;

                for (var sy = 0; sy < samples; sy++)
                {
                    for (var sx = 0; sx < samples; sx++)
                    {
                        var px = x + (sx + 0.5) * step;
                        var py = y + (sy + 0.5) * step;
                        var dx = px - center;
                        var dy = py - center;
                        var distance = Math.Sqrt(dx * dx + dy * dy);

                        if (distance <= outer) ring++;
                        if (distance <= radius) disc++;

                        if (distance <= dotRadius)
                        {
                            glyph++;
                            continue;
                        }

                        // 电波：朝右上张开的两道弧。
                        foreach (var arcRadius in arcRadii)
                        {
                            if (distance < arcRadius - arcWidth / 2 || distance > arcRadius + arcWidth / 2) continue;

                            // 屏幕坐标里 y 向下：270° 是上、0° 是右。
                            var angle = Math.Atan2(dy, dx) * 180 / Math.PI;
                            if (angle < 0) angle += 360;

                            if (angle >= arcStart && angle <= arcEnd)
                            {
                                glyph++;
                                break;
                            }
                        }
                    }
                }

                var ringCoverage = ring / total;
                var discCoverage = disc / total;
                var glyphCoverage = glyph / total;

                if (ringCoverage <= 0 && discCoverage <= 0 && glyphCoverage <= 0) continue;

                var index = (y * Master + x) * 4;

                // 先铺白环，再盖绿底，最后画白色电波。
                Blend(pixels, index, 0xFF, 0xFF, 0xFF, ringCoverage);
                Blend(pixels, index, BadgeColor.B, BadgeColor.G, BadgeColor.R, discCoverage);
                Blend(pixels, index, 0xFF, 0xFF, 0xFF, glyphCoverage);
            }
        }
    }

    /// <summary>把 ICO 里的某一帧导出成 PNG，方便肉眼核对（自检用）。</summary>
    public static string ExportPng(string icoFile, int size, string outputPng)
    {
        var (side, pixels) = Frame(File.ReadAllBytes(icoFile), size);

        File.WriteAllBytes(outputPng, EncodePng(pixels, side));
        return outputPng;
    }

    // ------------------------------------------------------------------ 读 ICO

    /// <summary>取最接近 <paramref name="preferSize"/> 的一帧（没有就退到最大的），返回 BGRA。</summary>
    private static (int Side, byte[] Bgra) Frame(byte[] ico, int preferSize)
    {
        if (ico.Length < 6 || ico[0] != 0 || ico[1] != 0 || ico[2] != 1 || ico[3] != 0)
        {
            throw new InvalidOperationException("不是 ICO 文件。");
        }

        var count = BitConverter.ToUInt16(ico, 4);
        var best = -1;
        var bestScore = int.MaxValue;
        var bestSide = 0;

        for (var i = 0; i < count; i++)
        {
            var entry = 6 + i * 16;

            if (entry + 16 > ico.Length) break;

            var side = ico[entry] == 0 ? 256 : ico[entry];
            var score = Math.Abs(side - preferSize);

            if (score >= bestScore) continue;

            bestScore = score;
            best = entry;
            bestSide = side;
        }

        if (best < 0) throw new InvalidOperationException("ICO 里没有任何帧。");

        var length = (int)BitConverter.ToUInt32(ico, best + 8);
        var offset = (int)BitConverter.ToUInt32(ico, best + 12);

        return (bestSide, DecodeFrame(ico.AsSpan(offset, length).ToArray(), bestSide));
    }

    /// <summary>最大的一帧：官方 code.ico 里最大帧是 256 的 PNG，正合适做母版。</summary>
    private static (int Side, byte[] Bgra) LargestFrame(byte[] ico)
    {
        var side = 0;
        var count = ico.Length >= 6 ? BitConverter.ToUInt16(ico, 4) : 0;

        for (var i = 0; i < count; i++)
        {
            var entry = 6 + i * 16;
            if (entry + 16 > ico.Length) break;

            side = Math.Max(side, ico[entry] == 0 ? 256 : ico[entry]);
        }

        return Frame(ico, side == 0 ? 256 : side);
    }

    /// <summary>ICO 帧有两种存法：PNG 压缩（大图）和裸 DIB（小图），都转成自上而下的 BGRA。</summary>
    private static byte[] DecodeFrame(byte[] data, int side)
    {
        // PNG 帧交给 Avalonia/Skia 解，省得自己写 inflate 之外的解析。
        if (data.Length > 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
        {
            return DecodePng(data);
        }

        var headerSize = (int)BitConverter.ToUInt32(data, 0);
        var bitCount = BitConverter.ToUInt16(data, 14);

        if (bitCount != 32)
        {
            throw new InvalidOperationException($"暂不支持 {bitCount}bpp 的 ICO 帧，请用 32bpp 源图。");
        }

        var width = (int)BitConverter.ToUInt32(data, 4);
        var height = (int)BitConverter.ToUInt32(data, 8) / 2; // DIB 里的高是「图像 + 掩码」两倍

        var result = new byte[width * height * 4];
        var stride = width * 4;

        for (var y = 0; y < height; y++)
        {
            var src = headerSize + (height - 1 - y) * stride; // DIB 自下而上
            Buffer.BlockCopy(data, src, result, y * stride, stride);
        }

        return result;
    }

    /// <summary>用 Avalonia（Skia）解 PNG 帧，取 BGRA 像素。</summary>
    private static byte[] DecodePng(byte[] png)
    {
        using var stream = new MemoryStream(png);
        using var bitmap = new Bitmap(stream);

        var width = bitmap.PixelSize.Width;
        var height = bitmap.PixelSize.Height;
        var pixels = new byte[width * height * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);

        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, width, height), handle.AddrOfPinnedObject(), pixels.Length, width * 4);
        }
        finally
        {
            handle.Free();
        }

        return pixels;
    }

    /// <summary>窗口图标用：把 ICO 里最大的一帧编码成 PNG 字节。</summary>
    public static byte[]? BestFramePng(byte[] ico)
    {
        try
        {
            var (side, pixels) = LargestFrame(ico);
            return EncodePng(pixels, side);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>把 BGRA 像素按覆盖率叠一层不透明色（预乘运算，避免边缘发黑）。</summary>
    private static void Blend(byte[] pixels, int index, byte b, byte g, byte r, double coverage)
    {
        if (coverage <= 0) return;

        var alpha = pixels[index + 3] / 255.0;
        var result = alpha + coverage * (1 - alpha);

        if (result <= 0)
        {
            pixels[index + 3] = 0;
            return;
        }

        double Channel(byte value, byte target) =>
            (value * alpha * (1 - coverage) + target * coverage) / result;

        pixels[index] = (byte)Math.Round(Channel(pixels[index], b));
        pixels[index + 1] = (byte)Math.Round(Channel(pixels[index + 1], g));
        pixels[index + 2] = (byte)Math.Round(Channel(pixels[index + 2], r));
        pixels[index + 3] = (byte)Math.Round(result * 255);
    }

    /// <summary>双线性放大 / 面积平均缩小，都按预乘 alpha 算，边缘不会渗黑边。</summary>
    private static byte[] Resample(byte[] source, int from, int to)
    {
        var result = new byte[to * to * 4];
        var scale = (double)from / to;

        for (var y = 0; y < to; y++)
        {
            var y0 = (int)(y * scale);
            var y1 = Math.Min(from - 1, (int)((y + 1) * scale - 0.0001));
            if (y1 < y0) y1 = y0;

            for (var x = 0; x < to; x++)
            {
                var x0 = (int)(x * scale);
                var x1 = Math.Min(from - 1, (int)((x + 1) * scale - 0.0001));
                if (x1 < x0) x1 = x0;

                double sumB = 0, sumG = 0, sumR = 0, sumA = 0;
                var count = 0;

                for (var sy = y0; sy <= y1; sy++)
                {
                    for (var sx = x0; sx <= x1; sx++)
                    {
                        var i = (sy * from + sx) * 4;
                        var a = source[i + 3] / 255.0;

                        sumB += source[i] * a;
                        sumG += source[i + 1] * a;
                        sumR += source[i + 2] * a;
                        sumA += a;
                        count++;
                    }
                }

                var o = (y * to + x) * 4;

                if (count == 0 || sumA <= 0)
                {
                    result[o] = result[o + 1] = result[o + 2] = result[o + 3] = 0;
                    continue;
                }

                // 还原成非预乘
                result[o] = (byte)Math.Clamp(Math.Round(sumB / sumA), 0, 255);
                result[o + 1] = (byte)Math.Clamp(Math.Round(sumG / sumA), 0, 255);
                result[o + 2] = (byte)Math.Clamp(Math.Round(sumR / sumA), 0, 255);
                result[o + 3] = (byte)Math.Clamp(Math.Round(sumA / count * 255), 0, 255);
            }
        }

        return result;
    }

    // ------------------------------------------------------------------ PNG / ICO 编码

    private static byte[] EncodePng(byte[] bgra, int size)
    {
        // RGBA 行首加 filter 0（不过滤），直接交给 zlib。
        var raw = new byte[size * (size * 4 + 1)];

        for (var y = 0; y < size; y++)
        {
            var rowStart = y * (size * 4 + 1);
            raw[rowStart] = 0;

            for (var x = 0; x < size; x++)
            {
                var i = (y * size + x) * 4;
                var o = rowStart + 1 + x * 4;

                raw[o] = bgra[i + 2];     // R
                raw[o + 1] = bgra[i + 1]; // G
                raw[o + 2] = bgra[i];     // B
                raw[o + 3] = bgra[i + 3]; // A
            }
        }

        byte[] compressed;

        using (var output = new MemoryStream())
        {
            using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }

            compressed = output.ToArray();
        }

        using var png = new MemoryStream();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        var header = new byte[13];
        WriteBigEndian(header, 0, size);
        WriteBigEndian(header, 4, size);
        header[8] = 8;  // bit depth
        header[9] = 6;  // RGBA
        header[10] = 0;
        header[11] = 0;
        header[12] = 0;

        WriteChunk(png, "IHDR", header);
        WriteChunk(png, "IDAT", compressed);
        WriteChunk(png, "IEND", []);

        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var length = new byte[4];
        WriteBigEndian(length, 0, data.Length);
        stream.Write(length);

        var typeBytes = new[] { (byte)type[0], (byte)type[1], (byte)type[2], (byte)type[3] };
        stream.Write(typeBytes);
        stream.Write(data);

        var crc = Crc32(typeBytes, data);
        var crcBytes = new byte[4];
        WriteBigEndian(crcBytes, 0, (int)crc);
        stream.Write(crcBytes);
    }

    private static byte[] EncodeIco(List<(int Size, byte[] Bgra)> frames)
    {
        // 每帧都编成 DIB（BITMAPINFOHEADER + BGRA 倒序行 + AND 掩码）。
        // 不用 PNG 压缩帧：Windows 的 Vista+ 认，但不少读 ICO 的库只认 DIB。
        var images = frames.Select(frame => (frame.Size, Data: EncodeDib(frame.Bgra, frame.Size))).ToList();

        using var ico = new MemoryStream();

        // ICONDIR
        ico.Write([0, 0, 1, 0]);
        ico.Write([(byte)(images.Count & 0xFF), (byte)(images.Count >> 8)]);

        var offset = 6 + images.Count * 16;

        foreach (var (size, data) in images)
        {
            ico.WriteByte((byte)(size >= 256 ? 0 : size)); // 宽：256 记作 0
            ico.WriteByte((byte)(size >= 256 ? 0 : size)); // 高
            ico.WriteByte(0);                              // 调色板数
            ico.WriteByte(0);                              // 保留
            ico.Write([1, 0]);                             // planes
            ico.Write([32, 0]);                            // 位深

            var lengthBytes = new byte[4];
            WriteLittleEndian(lengthBytes, 0, data.Length);
            ico.Write(lengthBytes);

            var offsetBytes = new byte[4];
            WriteLittleEndian(offsetBytes, 0, offset);
            ico.Write(offsetBytes);

            offset += data.Length;
        }

        foreach (var (_, data) in images) ico.Write(data);

        return ico.ToArray();
    }

    /// <summary>ICO 里的 BMP 帧：高度写两倍（图像 + 掩码），像素行自下而上。</summary>
    private static byte[] EncodeDib(byte[] bgra, int size)
    {
        var maskStride = (size + 31) / 32 * 4;   // AND 掩码每行 32 位对齐
        var imageBytes = size * size * 4;
        var maskBytes = maskStride * size;

        var buffer = new byte[40 + imageBytes + maskBytes];

        // BITMAPINFOHEADER
        WriteLittleEndian(buffer, 0, 40);
        WriteLittleEndian(buffer, 4, size);
        WriteLittleEndian(buffer, 8, size * 2);
        WriteLittleEndian(buffer, 12, 1);        // planes
        WriteLittleEndian(buffer, 14, 32);       // bit count
        WriteLittleEndian(buffer, 20, imageBytes + maskBytes);

        // 像素：自下而上
        for (var y = 0; y < size; y++)
        {
            var source = (size - 1 - y) * size * 4;
            Buffer.BlockCopy(bgra, source, buffer, 40 + y * size * 4, size * 4);
        }

        // AND 掩码全 0：透明度交给 alpha 通道。
        var maskStart = 40 + imageBytes;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var alpha = bgra[((size - 1 - y) * size + x) * 4 + 3];

                if (alpha != 0) continue;

                // 完全透明的像素在掩码里置 1（1 = 透明）。
                buffer[maskStart + y * maskStride + x / 8] |= (byte)(0x80 >> (x % 8));
            }
        }

        return buffer;
    }

    private static void WriteLittleEndian(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    private static void WriteBigEndian(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static uint[]? _crcTable;

    private static uint Crc32(byte[] first, byte[] second)
    {
        _crcTable ??= BuildCrcTable();

        var crc = 0xFFFFFFFFu;

        foreach (var b in first) crc = _crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in second) crc = _crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];

        for (uint n = 0; n < 256; n++)
        {
            var c = n;

            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
