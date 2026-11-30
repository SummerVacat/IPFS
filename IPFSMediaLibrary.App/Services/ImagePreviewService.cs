using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SkiaSharp;
using System.Runtime.InteropServices;

namespace IPFSMediaLibrary.Services;

/// <summary>
/// 图片预览服务：负责从 IPFS 取图、缩放，并在 UI 线程创建 Avalonia 位图。
/// 解码与缩放基于 SkiaSharp，全程放在后台线程，避免阻塞界面。
/// </summary>
public sealed class ImagePreviewService
{
    /// <summary>按 CID 加载图片，缩放到指定尺寸内并转换为 Avalonia 位图</summary>
    public static async Task<Bitmap?> LoadAsync(string cid, int maxWidth, int maxHeight, CancellationToken token = default)
    {
        // ① 后台线程：下载、解码与缩放（CPU 密集部分完全离开 UI 线程）
        var (pixels, width, height) = await Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();

            using var stream = await IPFSHttpAPI
                .DownloadAsync(IPFSHttpAPI.BuildCommand("cat", cid), token)
                .ConfigureAwait(false);

            //先整体读入内存，避免非可寻址的网络流导致解码失败
            using var buffered = new MemoryStream();
            await stream.CopyToAsync(buffered, token).ConfigureAwait(false);
            buffered.Position = 0;

            using var original = SKBitmap.Decode(buffered)
                ?? throw new InvalidOperationException($"无法解码图片：{cid}");

            var (w, h) = FitInside(original.Width, original.Height, maxWidth, maxHeight);
            using var resized = original.Resize(
                new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None))
                ?? throw new InvalidOperationException($"图片缩放失败：{cid}");

            //逐行拷贝，兼容 RowBytes 大于 width*4 的情况
            var data = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                Marshal.Copy(resized.GetPixels() + y * resized.RowBytes, data, y * w * 4, w * 4);

            return (data, w, h);
        }, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();

        // ② UI 线程：仅创建位图并拷贝像素（一次内存拷贝，极快）
        return await Dispatcher.UIThread.InvokeAsync<Bitmap?>(() =>
        {
            token.ThrowIfCancellationRequested();

            var bitmap = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul); //Skia 输出为预乘 Alpha

            using (var fb = bitmap.Lock())
            {
                // 逐行拷贝，处理 stride 可能大于 width*4 的情况
                int srcStride = width * 4;
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(
                        pixels, y * srcStride,
                        fb.Address + y * fb.RowBytes,
                        srcStride);
                }
            }
            return bitmap;
        }, DispatcherPriority.Render);
    }

    /// <summary>加载专辑封面（文件名主名为 Cover 的文件）</summary>
    public static Task<Bitmap?> LoadCoverAsync(Album album, int maxWidth, int maxHeight, CancellationToken token = default)
    {
        var cover = album.Files?.FirstOrDefault(file => string.Equals(Path.GetFileNameWithoutExtension(file.Name), "Cover", StringComparison.OrdinalIgnoreCase));
        return cover == null ? Task.FromResult<Bitmap?>(null) : LoadAsync(cover.Cid, maxWidth, maxHeight, token);
    }

    /// <summary>等比缩放到指定边界内，不放大</summary>
    static (int Width, int Height) FitInside(int width, int height, int maxWidth, int maxHeight)
    {
        if (width <= maxWidth && height <= maxHeight) return (width, height);
        double scale = Math.Min((double)maxWidth / width, (double)maxHeight / height);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
}
