using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PhotoLensWin.Core;
using SkiaSharp;

namespace PhotoLensWin.App.Services;

/// <summary>
/// 缩略图缓存：异步生成 + 有上限（300 张），LRU 淘汰，并发 4。
/// 对应 Mac 版 ThumbnailStore。
/// </summary>
public sealed class ThumbnailStore : IDisposable
{
    private sealed class Entry
    {
        public Bitmap? Bitmap;
        // Avalonia Bitmap 直接引用 SKBitmap 的像素指针，必须让底层缓冲活到 Bitmap 释放之后
        public SKBitmap? Backing;
        public DateTime LastAccessTime = DateTime.UtcNow;

        public void Dispose()
        {
            try { Bitmap?.Dispose(); } catch { }
            try { Backing?.Dispose(); } catch { }
            Bitmap = null;
            Backing = null;
        }
    }

    private readonly record struct Decoded(Bitmap Bitmap, SKBitmap? Backing);

    // 路径按 Windows 语义大小写不敏感，否则同一文件会因大小写差异缓存两份
    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    // 同路径单飞：并发请求共享一次解码，避免重复解码与覆盖缓存泄漏
    private readonly ConcurrentDictionary<string, Task<Bitmap?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    // 解码放后台线程池；高优先级（前 N 张）用独立通道（2 并发，跳过普通队列）
    private readonly SemaphoreSlim _gate = new(4, 4);
    private readonly SemaphoreSlim _highPriorityGate = new(2, 2);
    private readonly int _maxCount = 300;
    private volatile bool _disposed;

    /// <summary>加载并缓存缩略图；已缓存则立即返回，否则后台解码。
    /// highPriority=true 时绕过普通队列，用独立的 2 并发通道，优先完成前 N 张。</summary>
    public Task<Bitmap?> LoadAsync(string path, bool highPriority = false)
    {
        if (_disposed) return Task.FromResult<Bitmap?>(null);

        var cached = GetCached(path);
        if (cached is not null) return Task.FromResult<Bitmap?>(cached);

        while (true)
        {
            if (_inFlight.TryGetValue(path, out var running)) return running;

            var tcs = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_inFlight.TryAdd(path, tcs.Task)) continue;

            _ = Task.Run(() => LoadCoreAsync(path, highPriority, tcs));
            return tcs.Task;
        }
    }

    private async Task LoadCoreAsync(string path, bool highPriority, TaskCompletionSource<Bitmap?> tcs)
    {
        try
        {
            var gate = highPriority ? _highPriorityGate : _gate;
            bool acquired = false;
            try
            {
                await gate.WaitAsync().ConfigureAwait(false);
                acquired = true;
            }
            catch (ObjectDisposedException)
            {
                tcs.TrySetResult(null);
                return;
            }

            try
            {
                var cached = GetCached(path);
                if (cached is not null)
                {
                    tcs.TrySetResult(cached);
                    return;
                }

                var decoded = await Task.Run(() => DecodeOriented(path)).ConfigureAwait(false);
                if (_disposed || decoded is null)
                {
                    decoded?.Bitmap.Dispose();
                    decoded?.Backing?.Dispose();
                    tcs.TrySetResult(null);
                    return;
                }

                var entry = new Entry
                {
                    Bitmap = decoded.Value.Bitmap,
                    Backing = decoded.Value.Backing,
                    LastAccessTime = DateTime.UtcNow,
                };
                PutEntry(path, entry);
                tcs.TrySetResult(entry.Bitmap);
            }
            finally
            {
                if (acquired)
                {
                    try { gate.Release(); } catch (ObjectDisposedException) { /* 关闭窗口时信号量已释放 */ }
                }
            }
        }
        catch
        {
            tcs.TrySetResult(null);
        }
        finally
        {
            _inFlight.TryRemove(path, out _);
        }
    }

    /// <summary>缩略图解码并按 EXIF 方向摆正：与主图显示方向保持一致（竖拍不会在胶片栏横躺）。</summary>
    private static Decoded? DecodeOriented(string path)
    {
        SKBitmap? full = null;
        SKBitmap? rotated = null;
        try
        {
            int origin;
            using (var probeStream = File.OpenRead(path))
            using (var codec = SKCodec.Create(probeStream))
            {
                if (codec is null) return null;
                var info = codec.Info;
                long pixels = (long)info.Width * info.Height;
                if (pixels <= 0 || pixels > ImageGuards.MaxPixelCount) return null;
                origin = (int)codec.EncodedOrigin;
            }

            // 绝大多数照片方向为 1：沿用原来的 DecodeToWidth 快速路径（高质量缩小，避免整图解码）
            if (origin is < 2 or > 8)
            {
                using var fastStream = File.OpenRead(path);
                var fast = Bitmap.DecodeToWidth(fastStream, 220, BitmapInterpolationMode.HighQuality);
                return fast is null ? null : new Decoded(fast, null);
            }

            // 方向 2–8：先解码再按 EXIF 方向旋转并缩到 220 显示宽度
            using var stream = File.OpenRead(path);
            full = SKBitmap.Decode(stream);
            if (full is null) return null;

            bool swapped = origin is >= 5 and <= 8;
            int displayWidth = swapped ? full.Height : full.Width;
            double ratio = Math.Min(1.0, 220.0 / Math.Max(1, displayWidth));

            var (m, dw, dh) = DisplayOrientation.Compose(origin, 0, full.Width, full.Height);
            int outW = Math.Max(1, (int)Math.Round(dw * ratio));
            int outH = Math.Max(1, (int)Math.Round(dh * ratio));
            rotated = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(rotated))
            {
                canvas.Clear(SKColors.Transparent);
                using var paint = new SKPaint { FilterQuality = SKFilterQuality.High };
                var skMatrix = new SKMatrix
                {
                    ScaleX = (float)(m.A * ratio),
                    SkewX = (float)(m.C * ratio),
                    TransX = (float)(m.E * ratio),
                    SkewY = (float)(m.B * ratio),
                    ScaleY = (float)(m.D * ratio),
                    TransY = (float)(m.F * ratio),
                    Persp2 = 1,
                };
                canvas.SetMatrix(skMatrix);
                canvas.DrawBitmap(full, 0, 0, paint);
            }

            var bitmap = new Bitmap(
                PixelFormat.Bgra8888,
                AlphaFormat.Premul,
                rotated.GetPixels(),
                new PixelSize(outW, outH),
                new Vector(96, 96),
                rotated.RowBytes);
            return new Decoded(bitmap, rotated);
        }
        catch
        {
            try { rotated?.Dispose(); } catch { }
            return null;
        }
        finally
        {
            try { full?.Dispose(); } catch { }
        }
    }

    private void PutEntry(string path, Entry entry)
    {
        Entry? replaced = null;
        if (_cache.TryGetValue(path, out var existing) && !ReferenceEquals(existing, entry))
            replaced = existing;
        _cache[path] = entry;
        // 覆盖同路径旧条目：旧位图必须显式释放，否则被丢弃后无人回收
        replaced?.Dispose();
        EvictIfNeeded(path);
    }

    /// <summary>由宿主注入：返回 true 的位图当前仍显示在界面上，淘汰时必须跳过，否则会释放正在渲染的位图。</summary>
    public Func<Bitmap, bool>? IsProtected { get; set; }

    /// <summary>LRU 淘汰：按 LastAccessTime 最旧的先删。
    /// 本次刚解码、即将交给界面的位图（protectKey）永不淘汰；全部在用时不强行淘汰，允许暂时超出上限。</summary>
    private void EvictIfNeeded(string protectKey)
    {
        while (_cache.Count > _maxCount)
        {
            string? oldest = null;
            DateTime oldestTime = DateTime.MaxValue;
            foreach (var (key, entry) in _cache)
            {
                if (string.Equals(key, protectKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.Bitmap is null) continue;
                if (IsProtected?.Invoke(entry.Bitmap) == true) continue;
                if (entry.LastAccessTime < oldestTime)
                {
                    oldestTime = entry.LastAccessTime;
                    oldest = key;
                }
            }
            if (oldest is null) break;
            if (_cache.TryRemove(oldest, out var removed))
            {
                removed.Dispose();
            }
        }
    }

    /// <summary>同步查询缓存，未命中返回 null。命中时更新访问时间。</summary>
    public Bitmap? GetCached(string path)
    {
        if (_cache.TryGetValue(path, out var entry))
        {
            lock (entry)
            {
                if (entry.Bitmap is not null)
                {
                    entry.LastAccessTime = DateTime.UtcNow;
                    return entry.Bitmap;
                }
            }
        }
        return null;
    }

    public void Prefetch(string path) { _ = LoadAsync(path); }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gate.Dispose();
        _highPriorityGate.Dispose();
        foreach (var (_, entry) in _cache)
        {
            entry.Dispose();
        }
        _cache.Clear();
    }
}
