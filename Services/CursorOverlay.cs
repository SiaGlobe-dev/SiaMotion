/* MIT License · Copyright (c) 2026 Elena Me · SiaMotion (SiaGlobe, SiaPLC) · Source: https://siaplc.ru · MANIFEST-CODE-MIT */
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SiaMotion.Services;

/// <summary>
/// Рисует поверх захваченного кадра настоящий указатель и отклик на нажатие кнопок.
/// Кадр окна из PrintWindow не содержит системного курсора, поэтому координаты и события
/// мыши снимаются отдельно низкоуровневым хуком. Оверлей живёт только в записи:
/// на экран и в окно SiaMotion он ничего не добавляет.
/// </summary>
internal sealed class CursorOverlay : IDisposable
{
    private const int WhMouseLowLevel = 14;
    private const uint GaRoot = 2;
    private const uint WmQuit = 0x0012;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonDown = 0x0204;
    private const int WmRButtonUp = 0x0205;
    private const uint PmNoRemove = 0x0000;
    private const int VkLeftButton = 0x01;
    private const int VkRightButton = 0x02;

    private static readonly long ClickLifeTicks = (long)(Stopwatch.Frequency * 0.42);

    private readonly IntPtr _targetHandle;
    private readonly IntPtr _targetRoot;
    private readonly object _gate = new();
    private readonly List<PointerPulse> _pulses = new();
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private LowLevelMouseProc? _hookProc;
    private IntPtr _hook;
    private uint _hookThreadId;
    private NativeMethods.Point _point;
    private bool _virtualActive;
    private bool _virtualVisible;
    private bool _virtualLeftDown;
    private bool _virtualRightDown;
    private int _virtualX;
    private int _virtualY;
    private bool _disposed;
    private string? _startError;

    private sealed class PointerPulse
    {
        public int X;
        public int Y;
        public long UpTicks;
        public bool Right;
    }

    private readonly record struct PulseState(int X, int Y, long UpTicks, bool Right);

    private sealed record VisualState(NativeMethods.Point Point, bool VirtualActive, bool VirtualVisible, NativeMethods.Point VirtualPoint, PulseState[] Pulses);

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MsllHookStruct
    {
        public NativeMethods.Point Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    public string? StartError
    {
        get
        {
            lock (_gate)
            {
                return _startError;
            }
        }
    }

    public CursorOverlay(IntPtr targetHandle)
    {
        _targetHandle = targetHandle;
        _targetRoot = GetAncestor(targetHandle, GaRoot);
        _thread = new Thread(HookThread)
        {
            IsBackground = true,
            Name = "SiaMotion.Pointer",
        };
        _thread.Start();
        if (!_ready.Wait(3000))
        {
            lock (_gate)
            {
                _startError = "поток перехвата мыши не запустился";
            }
        }

        var error = StartError;
        if (!string.IsNullOrWhiteSpace(error))
        {
            Log.Write("курсор: " + error + " — запись идёт без указателя");
        }
    }

    private void HookThread()
    {
        try
        {
            _hookThreadId = GetCurrentThreadId();
            // Создаём очередь сообщений до установки хука: иначе PostThreadMessage(WM_QUIT)
            // может прийти раньше первого GetMessage.
            PeekMessage(out _, IntPtr.Zero, 0, 0, PmNoRemove);
            if (GetCursorPos(out var initial))
            {
                lock (_gate)
                {
                    _point = initial;
                }
            }

            _hookProc = HookCallback;
            _hook = SetWindowsHookEx(WhMouseLowLevel, _hookProc, NativeMethods.GetModuleHandle(null), 0);
            if (_hook == IntPtr.Zero)
            {
                var code = Marshal.GetLastWin32Error();
                lock (_gate)
                {
                    _startError = "не удалось перехватить мышь: " + new Win32Exception(code).Message;
                }
                _ready.Set();
                return;
            }

            _ready.Set();
            while (true)
            {
                var result = GetMessage(out var message, IntPtr.Zero, 0, 0);
                if (result <= 0) break;
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        catch (Exception exception)
        {
            lock (_gate)
            {
                _startError = exception.Message;
            }
            _ready.Set();
            Log.Error("поток курсора", exception);
        }
        finally
        {
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_disposed)
        {
            try
            {
                var info = Marshal.PtrToStructure<MsllHookStruct>(lParam);
                var message = unchecked((int)wParam.ToInt64());
                var now = Stopwatch.GetTimestamp();
                lock (_gate)
                {
                    OnMouseMessage(message, info.Point, now);
                }
            }
            catch
            {
                // Сбой перехвата одного события не должен ломать запись окна.
            }
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private void OnMouseMessage(int message, NativeMethods.Point point, long now)
    {
        _point = point;
        if (_virtualActive) return;
        switch (message)
        {
            case WmMouseMove:
                foreach (var pulse in _pulses)
                {
                    if (pulse.UpTicks == 0)
                    {
                        pulse.X = point.X;
                        pulse.Y = point.Y;
                    }
                }
                break;
            case WmLButtonDown:
                AddPulse(point, right: false);
                break;
            case WmLButtonUp:
                ReleasePulse(point, right: false, now);
                break;
            case WmRButtonDown:
                AddPulse(point, right: true);
                break;
            case WmRButtonUp:
                ReleasePulse(point, right: true, now);
                break;
        }
    }

    private void AddPulse(NativeMethods.Point point, bool right)
    {
        if (!IsOverTarget(point)) return;
        _pulses.Add(new PointerPulse { X = point.X, Y = point.Y, Right = right });
    }

    private void ReleasePulse(NativeMethods.Point point, bool right, long now)
    {
        for (var index = _pulses.Count - 1; index >= 0; index--)
        {
            var pulse = _pulses[index];
            if (pulse.Right != right || pulse.UpTicks != 0) continue;
            pulse.X = point.X;
            pulse.Y = point.Y;
            pulse.UpTicks = now;
            break;
        }
    }

    private bool IsOverTarget(NativeMethods.Point point)
    {
        if (_targetRoot == IntPtr.Zero) return false;
        var hit = WindowFromPoint(point);
        return hit != IntPtr.Zero && GetAncestor(hit, GaRoot) == _targetRoot;
    }

    private VisualState ReadState(long now)
    {
        lock (_gate)
        {
            for (var index = _pulses.Count - 1; index >= 0; index--)
            {
                var pulse = _pulses[index];
                if (pulse.UpTicks != 0 && now - pulse.UpTicks > ClickLifeTicks)
                {
                    _pulses.RemoveAt(index);
                }
            }

            var copy = new PulseState[_pulses.Count];
            for (var index = 0; index < copy.Length; index++)
            {
                var pulse = _pulses[index];
                copy[index] = new PulseState(pulse.X, pulse.Y, pulse.UpTicks, pulse.Right);
            }
            return new VisualState(_point, _virtualActive, _virtualVisible,
                new NativeMethods.Point { X = _virtualX, Y = _virtualY }, copy);
        }
    }

    /// <summary>
    /// Виртуальный указатель для computer-use и стендов: координаты nx/ny — доли клиентской
    /// области 0..1. С этого момента запись рисует его вместо системного курсора.
    /// </summary>
    public void VirtualMove(double nx, double ny)
    {
        if (_disposed || !double.IsFinite(nx) || !double.IsFinite(ny)) return;
        if (!NativeMethods.GetClientRect(_targetHandle, out var client) || client.Width <= 0 || client.Height <= 0) return;
        var origin = new NativeMethods.Point();
        if (!ClientToScreen(_targetHandle, ref origin)) return;
        lock (_gate)
        {
            if (!_virtualActive)
            {
                _virtualActive = true;
                _pulses.Clear();
            }
            var inside = nx >= 0 && nx <= 1 && ny >= 0 && ny <= 1;
            _virtualVisible = inside;
            if (!inside) return;
            _virtualX = origin.X + (int)Math.Round(nx * client.Width);
            _virtualY = origin.Y + (int)Math.Round(ny * client.Height);
            foreach (var pulse in _pulses)
            {
                if (pulse.UpTicks == 0)
                {
                    pulse.X = _virtualX;
                    pulse.Y = _virtualY;
                }
            }
        }
    }

    public void VirtualButton(bool right, bool down)
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (!_virtualActive)
            {
                _virtualActive = true;
                _pulses.Clear();
            }
            if (down)
            {
                if (right ? _virtualRightDown : _virtualLeftDown) return;
                if (right) _virtualRightDown = true; else _virtualLeftDown = true;
                if (_virtualVisible)
                {
                    _pulses.Add(new PointerPulse { X = _virtualX, Y = _virtualY, Right = right });
                }
            }
            else
            {
                if (right) _virtualRightDown = false; else _virtualLeftDown = false;
                var now = Stopwatch.GetTimestamp();
                for (var index = _pulses.Count - 1; index >= 0; index--)
                {
                    var pulse = _pulses[index];
                    if (pulse.Right != right || pulse.UpTicks != 0) continue;
                    pulse.UpTicks = now;
                    break;
                }
            }
        }
    }

    public void VirtualHide()
    {
        lock (_gate)
        {
            _virtualActive = true;
            _virtualVisible = false;
        }
    }

    /// <summary>
    /// Врисовать указатель в BGRA-кадр на месте. Возвращает true, если в кадр что-то добавлено.
    /// Координаты переводятся из экранных в клиентские и затем в пиксели итогового кадра:
    /// запись 1920 px из окна 1280 px получает тот же указатель, увеличенный вместе с окном.
    /// </summary>
    public bool Render(IntPtr windowHandle, CapturedFrame frame)
    {
        if (_disposed || frame.Width <= 0 || frame.Height <= 0) return false;
        if (!NativeMethods.GetClientRect(windowHandle, out var client) || client.Width <= 0 || client.Height <= 0) return false;
        var origin = new NativeMethods.Point();
        if (!ClientToScreen(windowHandle, ref origin)) return false;

        var now = Stopwatch.GetTimestamp();
        var state = ReadState(now);
        var point = state.VirtualActive ? state.VirtualPoint : state.Point;
        var sx = frame.Width / (double)client.Width;
        var sy = frame.Height / (double)client.Height;
        bool inside = point.X >= origin.X && point.X < origin.X + client.Width &&
                      point.Y >= origin.Y && point.Y < origin.Y + client.Height;
        var showPointer = inside && (state.VirtualActive ? state.VirtualVisible : IsOverTarget(point));
        if (!showPointer && state.Pulses.Length == 0) return false;

        var scale = Math.Clamp(Math.Min(frame.Width, frame.Height) / 900.0f, 0.8f, 1.45f);
        var drew = false;

        foreach (var pulse in state.Pulses)
        {
            var x = (float)((pulse.X - origin.X) * sx);
            var y = (float)((pulse.Y - origin.Y) * sy);
            var color = pulse.Right ? new Ink(46, 144, 250, 255) : new Ink(255, 159, 28, 255);
            if (pulse.UpTicks == 0)
            {
                DrawActiveRing(frame, x, y, color, scale);
            }
            else
            {
                var progress = Math.Clamp((now - pulse.UpTicks) / (double)ClickLifeTicks, 0.0, 1.0);
                DrawReleaseRing(frame, x, y, color, scale, progress);
            }
            drew = true;
        }

        if (showPointer)
        {
            DrawPointer(frame, (float)((point.X - origin.X) * sx), (float)((point.Y - origin.Y) * sy), scale);
            drew = true;
        }
        return drew;
    }

    // Рисуем прямо в BGRA-кадр: собственная маленькая растеризация без дополнительных
    // зависимостей и без копирования полного кадра. Цвет в Ink — обычный RGB, альфа отдельно.
    private readonly record struct Ink(byte R, byte G, byte B, byte A)
    {
        public Ink WithAlpha(double alpha) => new(R, G, B, (byte)Math.Clamp(alpha, 0.0, 255.0));
    }

    private readonly record struct Vec2(float X, float Y);

    private static void DrawActiveRing(CapturedFrame frame, float x, float y, Ink color, float scale)
    {
        var radius = 12.5f * scale;
        DrawDisc(frame, x, y, radius, color.WithAlpha(44));
        DrawRing(frame, x, y, radius, 2.6f * scale, color.WithAlpha(238));
    }

    private static void DrawReleaseRing(CapturedFrame frame, float x, float y, Ink color, float scale, double progress)
    {
        var eased = 1.0 - Math.Pow(1.0 - progress, 3.0);
        var radius = (float)((11.0 + 25.0 * eased) * scale);
        var width = (float)(3.0 * scale * (1.0 - 0.45 * progress));
        var alpha = 245.0 * Math.Pow(1.0 - progress, 1.5);
        DrawRing(frame, x, y, radius, width, color.WithAlpha(alpha));
        DrawDisc(frame, x, y, radius * 0.76f, color.WithAlpha(alpha * 0.23));
    }

    private static void DrawDisc(CapturedFrame frame, float cx, float cy, float radius, Ink color)
    {
        var minX = Math.Max(0, (int)Math.Floor(cx - radius - 1));
        var maxX = Math.Min(frame.Width - 1, (int)Math.Ceiling(cx + radius + 1));
        var minY = Math.Max(0, (int)Math.Floor(cy - radius - 1));
        var maxY = Math.Min(frame.Height - 1, (int)Math.Ceiling(cy + radius + 1));
        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                var dx = x + 0.5f - cx;
                var dy = y + 0.5f - cy;
                var distance = MathF.Sqrt(dx * dx + dy * dy);
                var coverage = Math.Clamp(radius - distance + 0.5f, 0f, 1f);
                if (coverage > 0) BlendPixel(frame, x, y, color, coverage);
            }
        }
    }

    private static void DrawRing(CapturedFrame frame, float cx, float cy, float radius, float width, Ink color)
    {
        var outer = radius + width * 0.5f + 1f;
        var minX = Math.Max(0, (int)Math.Floor(cx - outer));
        var maxX = Math.Min(frame.Width - 1, (int)Math.Ceiling(cx + outer));
        var minY = Math.Max(0, (int)Math.Floor(cy - outer));
        var maxY = Math.Min(frame.Height - 1, (int)Math.Ceiling(cy + outer));
        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                var dx = x + 0.5f - cx;
                var dy = y + 0.5f - cy;
                var distance = MathF.Sqrt(dx * dx + dy * dy);
                var coverage = Math.Clamp(width * 0.5f - MathF.Abs(distance - radius) + 0.5f, 0f, 1f);
                if (coverage > 0) BlendPixel(frame, x, y, color, coverage);
            }
        }
    }

    private static void BlendPixel(CapturedFrame frame, int x, int y, Ink color, double coverage)
    {
        if (x < 0 || y < 0 || x >= frame.Width || y >= frame.Height || coverage <= 0) return;
        var alpha = Math.Clamp(coverage, 0.0, 1.0) * color.A / 255.0;
        if (alpha <= 0) return;
        var index = y * frame.Stride + x * 4;
        var pixels = frame.Pixels;
        var inverse = 1.0 - alpha;
        pixels[index] = (byte)Math.Clamp((int)Math.Round(color.B * alpha + pixels[index] * inverse), 0, 255);
        pixels[index + 1] = (byte)Math.Clamp((int)Math.Round(color.G * alpha + pixels[index + 1] * inverse), 0, 255);
        pixels[index + 2] = (byte)Math.Clamp((int)Math.Round(color.R * alpha + pixels[index + 2] * inverse), 0, 255);
        pixels[index + 3] = 255;
    }

    private static void DrawPointer(CapturedFrame frame, float tipX, float tipY, float scale)
    {
        // Классическая стрелка: белая заливка, тёмный контур и лёгкая тень — читается
        // и на светлой LUMA-1, и на тёмных темах, не сливается с сеткой FBD.
        var shape = new[]
        {
            new Vec2(0, 0), new Vec2(0, 28), new Vec2(6.8f, 21.7f),
            new Vec2(11.2f, 31.5f), new Vec2(15.2f, 29.7f), new Vec2(10.8f, 19.8f),
            new Vec2(19.3f, 19.8f),
        };
        var points = new Vec2[shape.Length];
        var shadow = new Vec2[shape.Length];
        for (var index = 0; index < shape.Length; index++)
        {
            points[index] = new Vec2(tipX + shape[index].X * scale, tipY + shape[index].Y * scale);
            shadow[index] = new Vec2(points[index].X + 1.8f * scale, points[index].Y + 2.4f * scale);
        }
        DrawPolygon(frame, shadow, new Ink(0, 0, 0, 64), null, 0);
        DrawPolygon(frame, points, new Ink(255, 255, 255, 255), new Ink(18, 24, 38, 255), 2.15f * scale);
    }

    private static void DrawPolygon(CapturedFrame frame, Vec2[] points, Ink? fill, Ink? stroke, float strokeWidth)
    {
        var halfStroke = strokeWidth * 0.5f;
        var minX = float.MaxValue;
        var minY = float.MaxValue;
        var maxX = float.MinValue;
        var maxY = float.MinValue;
        foreach (var point in points)
        {
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
        }
        var left = Math.Max(0, (int)Math.Floor(minX - halfStroke - 1));
        var top = Math.Max(0, (int)Math.Floor(minY - halfStroke - 1));
        var right = Math.Min(frame.Width - 1, (int)Math.Ceiling(maxX + halfStroke + 1));
        var bottom = Math.Min(frame.Height - 1, (int)Math.Ceiling(maxY + halfStroke + 1));
        const int samples = 4;
        const int total = samples * samples;
        for (var y = top; y <= bottom; y++)
        {
            for (var x = left; x <= right; x++)
            {
                var inside = 0;
                var edge = 0;
                for (var sy = 0; sy < samples; sy++)
                {
                    for (var sx = 0; sx < samples; sx++)
                    {
                        var px = x + (sx + 0.5f) / samples;
                        var py = y + (sy + 0.5f) / samples;
                        if (PointInPolygon(px, py, points)) inside++;
                        if (stroke is not null && DistanceToEdgesSquared(px, py, points) <= halfStroke * halfStroke) edge++;
                    }
                }
                if (fill is not null && inside > 0) BlendPixel(frame, x, y, fill.Value, inside / (double)total);
                if (stroke is not null && edge > 0) BlendPixel(frame, x, y, stroke.Value, edge / (double)total);
            }
        }
    }

    private static bool PointInPolygon(float x, float y, Vec2[] points)
    {
        var inside = false;
        for (var i = 0; i < points.Length; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Length];
            if ((a.Y > y) != (b.Y > y) && x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }

    private static float DistanceToEdgesSquared(float x, float y, Vec2[] points)
    {
        var best = float.MaxValue;
        for (var i = 0; i < points.Length; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Length];
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var lengthSquared = dx * dx + dy * dy;
            var t = lengthSquared <= 0 ? 0 : Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / lengthSquared, 0f, 1f);
            var ex = x - (a.X + t * dx);
            var ey = y - (a.Y + t * dy);
            best = Math.Min(best, ex * ex + ey * ey);
        }
        return best;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            _pulses.Clear();
        }
        if (_hookThreadId != 0)
        {
            PostThreadMessage(_hookThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }
        if (_thread.IsAlive)
        {
            _thread.Join(1500);
        }
        _ready.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMethods.Msg message, IntPtr window, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref NativeMethods.Msg message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref NativeMethods.Msg message);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out NativeMethods.Msg message, IntPtr window, uint filterMin, uint filterMax, uint removeMode);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativeMethods.Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativeMethods.Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr window, ref NativeMethods.Point point);
}
