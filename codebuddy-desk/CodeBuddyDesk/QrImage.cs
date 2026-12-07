using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Octopus.Remote.Security;

namespace CodeBuddyDesk;

/// <summary>
/// 把配对链接画成二维码。
///
/// 编码器直接复用 Octopus 自己的 <c>QrCodeEncoder</c>（Octopus.Remote/Security/QrCode.cs），
/// 这样手机端扫出来的内容与官方桌面版生成的完全一致，都是 <c>octopus://pair?…</c>。
/// 每个模块按整数像素放大，位图尺寸与显示尺寸一致，避免插值模糊导致扫不出。
/// </summary>
public static class QrImage
{
    private const int QuietZoneModules = 4;

    /// <summary>
    /// 生成位图：按 <paramref name="targetPixels"/> 选一个整数放大倍数（不小于 3），
    /// 返回的 <c>Pixels</c> 是实际边长，显示时请把这个值同时设给 Width 与 Height。
    /// </summary>
    public static (WriteableBitmap Source, int Pixels) Create(string text, int targetPixels = 260)
    {
        var matrix = QrCodeEncoder.Encode(text, QrErrorCorrectionLevel.Medium);

        var modules = matrix.Size + QuietZoneModules * 2;
        var scale = Math.Max(3, targetPixels / modules);
        var width = modules * scale;
        var pixels = new byte[width * width * 4];

        // 全白打底（含静区）。
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0xFF;     // B
            pixels[i + 1] = 0xFF; // G
            pixels[i + 2] = 0xFF; // R
            pixels[i + 3] = 0xFF; // A
        }

        for (var y = 0; y < matrix.Size; y++)
        {
            for (var x = 0; x < matrix.Size; x++)
            {
                if (!matrix[x, y]) continue;

                var left = (x + QuietZoneModules) * scale;
                var top = (y + QuietZoneModules) * scale;

                for (var dy = 0; dy < scale; dy++)
                {
                    var row = (top + dy) * width;

                    for (var dx = 0; dx < scale; dx++)
                    {
                        var offset = (row + left + dx) * 4;
                        pixels[offset] = 0x00;
                        pixels[offset + 1] = 0x00;
                        pixels[offset + 2] = 0x00;
                        pixels[offset + 3] = 0xFF;
                    }
                }
            }
        }

        var bitmap = new WriteableBitmap(
            new PixelSize(width, width),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Unpremul);

        using (var buffer = bitmap.Lock())
        {
            // 锁出来的行跨度不一定等于 width*4，按行拷贝最稳。
            for (var y = 0; y < width; y++)
            {
                Marshal.Copy(pixels, y * width * 4, IntPtr.Add(buffer.Address, y * buffer.RowBytes), width * 4);
            }
        }

        return (bitmap, width);
    }
}
