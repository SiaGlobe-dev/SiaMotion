/* MIT License · Copyright (c) 2026 Elena Me · SiaMotion (SiaGlobe, SiaPLC) · Source: https://siaplc.ru · MANIFEST-CODE-MIT */
using System.Runtime.InteropServices;

namespace SiaMotion.Services;

internal sealed class CapturedFrame
{
    public required byte[] Pixels { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }

    public required int Stride { get; init; }
}

/// <summary>
/// Захват клиентской области через PrintWindow (PW_CLIENTONLY) с запасным
/// BitBlt из клиентского DC. Кадр — BGRA сверху вниз, без рамки окна.
/// </summary>
internal sealed class ClientAreaCapture
{
    private const int MaxPixels = 16 * 1024 * 1024;
    private IntPtr _screenFallbackHandle;

    /// <summary>Новая запись начинает проверку захвата с обычного PrintWindow.</summary>
    public void ResetScreenFallback() => _screenFallbackHandle = IntPtr.Zero;

    public bool TryCapture(IntPtr handle, int targetWidth, int targetHeight, out CapturedFrame? frame, out string error)
    {
        frame = null;
        error = string.Empty;

        if (!NativeMethods.IsWindow(handle))
        {
            error = "окно уже закрыто";
            return false;
        }

        if (!NativeMethods.GetClientRect(handle, out var client) || client.Width <= 0 || client.Height <= 0)
        {
            error = "у окна нет клиентской области (свёрнуто?)";
            return false;
        }

        var sourceWidth = client.Width;
        var sourceHeight = client.Height;
        var width = targetWidth > 0 ? targetWidth : sourceWidth;
        var height = targetHeight > 0 ? targetHeight : sourceHeight;
        if (width <= 0 || height <= 0)
        {
            error = "нулевой размер кадра";
            return false;
        }

        if ((long)width * height > MaxPixels)
        {
            error = "размер кадра больше 16 мегапикселей";
            return false;
        }

        // Если для этого окна PrintWindow уже дал чёрный буфер, не тратим на него
        // каждый кадр: сразу берём видимую клиентскую область с экрана (только foreground).
        if (_screenFallbackHandle == handle)
        {
            if (TryCaptureFromScreen(handle, sourceWidth, sourceHeight, width, height, out var fast) && fast is not null)
            {
                frame = fast;
                return true;
            }
            _screenFallbackHandle = IntPtr.Zero;
        }

        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            error = "нет экранного DC";
            return false;
        }

        var sourceDc = IntPtr.Zero;
        var sourceBitmap = IntPtr.Zero;
        var oldSource = IntPtr.Zero;
        var targetDc = IntPtr.Zero;
        var targetBitmap = IntPtr.Zero;
        var oldTarget = IntPtr.Zero;
        var ownTarget = false;

        try
        {
            sourceDc = NativeMethods.CreateCompatibleDC(screenDc);
            sourceBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, sourceWidth, sourceHeight);
            if (sourceDc == IntPtr.Zero || sourceBitmap == IntPtr.Zero)
            {
                error = "не удалось создать GDI-буфер";
                return false;
            }

            oldSource = NativeMethods.SelectObject(sourceDc, sourceBitmap);
            var printed = NativeMethods.PrintWindow(handle, sourceDc,
                NativeMethods.PwClientOnly | NativeMethods.PwRenderFullContent);
            if (!printed)
            {
                var windowDc = NativeMethods.GetDC(handle);
                if (windowDc != IntPtr.Zero)
                {
                    NativeMethods.BitBlt(sourceDc, 0, 0, sourceWidth, sourceHeight, windowDc, 0, 0,
                        NativeMethods.Srccopy | NativeMethods.CaptureBlt);
                    NativeMethods.ReleaseDC(handle, windowDc);
                }
            }

            targetDc = sourceDc;
            targetBitmap = sourceBitmap;
            if (width != sourceWidth || height != sourceHeight)
            {
                targetDc = NativeMethods.CreateCompatibleDC(screenDc);
                targetBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
                if (targetDc == IntPtr.Zero || targetBitmap == IntPtr.Zero)
                {
                    error = "не удалось создать буфер нужного размера";
                    return false;
                }

                oldTarget = NativeMethods.SelectObject(targetDc, targetBitmap);
                ownTarget = true;
                NativeMethods.SetStretchBltMode(targetDc, NativeMethods.Halftone);
                if (!NativeMethods.StretchBlt(targetDc, 0, 0, width, height,
                        sourceDc, 0, 0, sourceWidth, sourceHeight, NativeMethods.Srccopy))
                {
                    error = "не удалось уменьшить кадр";
                    return false;
                }
            }

            var header = new NativeMethods.BitmapInfoHeader
            {
                BiSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.BitmapInfoHeader>(),
                BiWidth = width,
                BiHeight = -height,
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = 0,
            };

            var pixels = new byte[width * height * 4];
            var lines = NativeMethods.GetDIBits(targetDc, targetBitmap, 0, (uint)height, pixels, ref header, 0);
            if (lines == 0)
            {
                error = "GetDIBits не отдал пиксели";
                return false;
            }

            // 32-битный DIB часто приходит с нулевой альфой. Запись окна должна быть непрозрачной.
            for (var index = 3; index < pixels.Length; index += 4)
            {
                pixels[index] = 255;
            }

            var captured = new CapturedFrame
            {
                Pixels = pixels,
                Width = width,
                Height = height,
                Stride = width * 4,
            };
            // WebView2 после перезапуска может отдать через PrintWindow полностью чёрный
            // буфер, хотя окно видно на экране. Для такого кадра берём видимую клиентскую
            // область экрана, только если записываемое окно действительно на переднем плане.
            if (IsNearlyBlack(pixels) &&
                TryCaptureFromScreen(handle, client.Width, client.Height, width, height, out var visible) &&
                visible is not null)
            {
                captured = visible;
                _screenFallbackHandle = handle;
            }
            frame = captured;
            return true;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            Log.Error("захват окна", exception);
            return false;
        }
        finally
        {
            if (ownTarget)
            {
                if (oldTarget != IntPtr.Zero) NativeMethods.SelectObject(targetDc, oldTarget);
                if (targetBitmap != IntPtr.Zero) NativeMethods.DeleteObject(targetBitmap);
                if (targetDc != IntPtr.Zero) NativeMethods.DeleteDC(targetDc);
            }

            if (oldSource != IntPtr.Zero) NativeMethods.SelectObject(sourceDc, oldSource);
            if (sourceBitmap != IntPtr.Zero) NativeMethods.DeleteObject(sourceBitmap);
            if (sourceDc != IntPtr.Zero) NativeMethods.DeleteDC(sourceDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private const int GaRoot = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr window, ref NativeMethods.Point point);

    private static bool IsNearlyBlack(byte[] pixels)
    {
        // Проверяем каждые ~4 КБ кадра: полноценный чёрный PrintWindow-результат
        // не содержит ни одного светлого пикселя фона/текста.
        var step = Math.Max(4, pixels.Length / 4096 / 4 * 4);
        for (var index = 0; index + 2 < pixels.Length; index += step)
        {
            if (pixels[index] > 8 || pixels[index + 1] > 8 || pixels[index + 2] > 8) return false;
        }
        return true;
    }

    /// <summary>Резервный захват видимого клиента окна, находящегося на переднем плане.</summary>
    private static bool TryCaptureFromScreen(IntPtr handle, int sourceWidth, int sourceHeight, int width, int height, out CapturedFrame? frame)
    {
        frame = null;
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero || GetAncestor(foreground, GaRoot) != GetAncestor(handle, GaRoot)) return false;
        var origin = new NativeMethods.Point();
        if (!ClientToScreen(handle, ref origin)) return false;

        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;
        var sourceDc = IntPtr.Zero;
        var sourceBitmap = IntPtr.Zero;
        var oldSource = IntPtr.Zero;
        var targetDc = IntPtr.Zero;
        var targetBitmap = IntPtr.Zero;
        var oldTarget = IntPtr.Zero;
        var ownTarget = false;
        try
        {
            sourceDc = NativeMethods.CreateCompatibleDC(screenDc);
            sourceBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, sourceWidth, sourceHeight);
            if (sourceDc == IntPtr.Zero || sourceBitmap == IntPtr.Zero) return false;
            oldSource = NativeMethods.SelectObject(sourceDc, sourceBitmap);
            if (!NativeMethods.BitBlt(sourceDc, 0, 0, sourceWidth, sourceHeight, screenDc, origin.X, origin.Y,
                    NativeMethods.Srccopy | NativeMethods.CaptureBlt)) return false;

            targetDc = sourceDc;
            targetBitmap = sourceBitmap;
            if (width != sourceWidth || height != sourceHeight)
            {
                targetDc = NativeMethods.CreateCompatibleDC(screenDc);
                targetBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
                if (targetDc == IntPtr.Zero || targetBitmap == IntPtr.Zero) return false;
                oldTarget = NativeMethods.SelectObject(targetDc, targetBitmap);
                ownTarget = true;
                NativeMethods.SetStretchBltMode(targetDc, NativeMethods.Halftone);
                if (!NativeMethods.StretchBlt(targetDc, 0, 0, width, height, sourceDc, 0, 0, sourceWidth, sourceHeight,
                        NativeMethods.Srccopy)) return false;
            }

            var header = new NativeMethods.BitmapInfoHeader
            {
                BiSize = Marshal.SizeOf<NativeMethods.BitmapInfoHeader>(),
                BiWidth = width,
                BiHeight = -height,
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = 0,
            };
            var pixels = new byte[width * height * 4];
            if (NativeMethods.GetDIBits(targetDc, targetBitmap, 0, (uint)height, pixels, ref header, 0) == 0) return false;
            for (var index = 3; index < pixels.Length; index += 4) pixels[index] = 255;
            frame = new CapturedFrame { Pixels = pixels, Width = width, Height = height, Stride = width * 4 };
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (ownTarget)
            {
                if (oldTarget != IntPtr.Zero) NativeMethods.SelectObject(targetDc, oldTarget);
                if (targetBitmap != IntPtr.Zero) NativeMethods.DeleteObject(targetBitmap);
                if (targetDc != IntPtr.Zero) NativeMethods.DeleteDC(targetDc);
            }
            if (oldSource != IntPtr.Zero) NativeMethods.SelectObject(sourceDc, oldSource);
            if (sourceBitmap != IntPtr.Zero) NativeMethods.DeleteObject(sourceBitmap);
            if (sourceDc != IntPtr.Zero) NativeMethods.DeleteDC(sourceDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
