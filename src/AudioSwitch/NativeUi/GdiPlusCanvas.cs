using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using AudioSwitch.AudioCore;

namespace AudioSwitch.NativeUi;

internal enum VectorGlyph
{
    None = 0,
    Headphones,
    Bluetooth,
    Speaker,
    SpeakerMuted,
    Mic,
    Music,
    Bolt,
    Laptop,
    Chip,
    Mirror,
    Play,
    Pause,
    Prev,
    Next,
    Swap,
    Pin,
    Settings,
    ChevronLeft,
    ChevronRight,
    Collapse,
    Close,
    Refresh,
    Moon,
    Search,
    Check
}

internal sealed class GdiPlusThumbnail : IDisposable
{
    private readonly object _lock = new();
    private IntPtr _bitmap;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public byte[] Bgra32Pixels { get; }

    public GdiPlusThumbnail(int width, int height, byte[] bgra32Pixels, IntPtr bitmap)
    {
        Width = width;
        Height = height;
        Bgra32Pixels = bgra32Pixels;
        _bitmap = bitmap;
    }

    internal IntPtr GetBitmapHandle()
    {
        lock (_lock)
        {
            return _disposed ? IntPtr.Zero : _bitmap;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_bitmap != IntPtr.Zero)
            {
                GdiPlusNative.GdipDisposeImage(_bitmap);
                _bitmap = IntPtr.Zero;
            }
        }
    }
}

/// <summary>
/// Offscreen 32-bit ARGB GDI+ surface backed by a reusable DIBSection for zero-WPF UpdateLayeredWindow rendering.
/// Loads zero DirectX/GPU driver DLLs into AuxHop's process space.
/// </summary>
internal sealed class LayeredDibSurface : IDisposable
{
    private IntPtr _memDc;
    private IntPtr _hBitmap;
    private IntPtr _oldBitmap;
    private IntPtr _bitsPtr;
    private int _capBytes;
    private int _width;
    private int _height;
    private bool _disposed;

    public int PixelWidth => _width;
    public int PixelHeight => _height;

    public GdiPlusContext BeginFrame(int width, int height, double dpiScale)
    {
        int pw = Math.Max(1, width);
        int ph = Math.Max(1, height);
        EnsureBuffer(pw, ph);

        unsafe
        {
            NativeMemory.Clear((void*)_bitsPtr, (nuint)(_width * _height * 4));
        }

        GdiPlusNative.EnsureStarted();
        GdiPlusNative.GdipCreateFromHDC(_memDc, out IntPtr g);
        GdiPlusNative.GdipSetSmoothingMode(g, 4);        // SmoothingModeAntiAlias
        GdiPlusNative.GdipSetTextRenderingHint(g, 3);    // Fallback hint for non-DIB GDI+ callers
        GdiPlusNative.GdipSetPixelOffsetMode(g, 4);      // PixelOffsetModeHalf
        GdiPlusNative.GdipSetInterpolationMode(g, 7);    // HighQualityBicubic
        if (Math.Abs(dpiScale - 1.0) > 0.001)
        {
            GdiPlusNative.GdipScaleWorldTransform(g, (float)dpiScale, (float)dpiScale, 0);
        }
        return new GdiPlusContext(g, _bitsPtr, _width, _height, dpiScale);
    }

    public void Present(IntPtr hwnd, int screenX, int screenY, byte globalAlpha = 255)
    {
        if (hwnd == IntPtr.Zero || _memDc == IntPtr.Zero) return;
        IntPtr screenDc = GdiPlusNative.GetDC(IntPtr.Zero);
        try
        {
            var ptDst = new GdiPlusNative.PointStruct { x = screenX, y = screenY };
            var size = new GdiPlusNative.SizeStruct { cx = _width, cy = _height };
            var ptSrc = new GdiPlusNative.PointStruct { x = 0, y = 0 };
            var blend = new GdiPlusNative.BlendFunction
            {
                BlendOp = 0, // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = globalAlpha,
                AlphaFormat = 1 // AC_SRC_ALPHA
            };
            GdiPlusNative.UpdateLayeredWindow(hwnd, screenDc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref blend, 2);
        }
        finally
        {
            if (screenDc != IntPtr.Zero) GdiPlusNative.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void EnsureBuffer(int pw, int ph)
    {
        if (pw == _width && ph == _height && _hBitmap != IntPtr.Zero) return;

        ReleaseBitmapOnly();

        if (_memDc == IntPtr.Zero)
        {
            IntPtr screenDc = GdiPlusNative.GetDC(IntPtr.Zero);
            _memDc = GdiPlusNative.CreateCompatibleDC(screenDc);
            if (screenDc != IntPtr.Zero) GdiPlusNative.ReleaseDC(IntPtr.Zero, screenDc);
        }

        var bmi = new GdiPlusNative.BitmapInfoHeader
        {
            biSize = (uint)Marshal.SizeOf<GdiPlusNative.BitmapInfoHeader>(),
            biWidth = pw,
            biHeight = -ph, // Top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        IntPtr refDc = GdiPlusNative.GetDC(IntPtr.Zero);
        try
        {
            _hBitmap = GdiPlusNative.CreateDIBSection(refDc, ref bmi, 0, out _bitsPtr, IntPtr.Zero, 0);
        }
        finally
        {
            if (refDc != IntPtr.Zero) GdiPlusNative.ReleaseDC(IntPtr.Zero, refDc);
        }

        if (_hBitmap != IntPtr.Zero)
        {
            _oldBitmap = GdiPlusNative.SelectObject(_memDc, _hBitmap);
            _width = pw;
            _height = ph;
            _capBytes = pw * ph * 4;
        }
    }

    private void ReleaseBitmapOnly()
    {
        if (_memDc != IntPtr.Zero && _oldBitmap != IntPtr.Zero)
        {
            GdiPlusNative.SelectObject(_memDc, _oldBitmap);
            _oldBitmap = IntPtr.Zero;
        }
        if (_hBitmap != IntPtr.Zero)
        {
            GdiPlusNative.DeleteObject(_hBitmap);
            _hBitmap = IntPtr.Zero;
        }
        _bitsPtr = IntPtr.Zero;
        _capBytes = 0;
    }

    public void ShrinkToCompact()
    {
        if (_width > 240 || _height > 64)
        {
            ReleaseBitmapOnly();
            _width = 0;
            _height = 0;
        }
    }

    public bool SavePng(string path)
    {
        if (_bitsPtr == IntPtr.Zero || _width <= 0 || _height <= 0) return false;
        GdiPlusNative.EnsureStarted();
        int stride = _width * 4;
        if (GdiPlusNative.GdipCreateBitmapFromScan0(_width, _height, stride, 0x26200A /* PixelFormat32bppPARGB */, _bitsPtr, out IntPtr bmp) != 0 || bmp == IntPtr.Zero)
            return false;
        try
        {
            Guid clsidPng = new("557CF406-1A04-11D3-9A73-0000F81EF32E");
            return GdiPlusNative.GdipSaveImageToFile(bmp, path, ref clsidPng, IntPtr.Zero) == 0;
        }
        finally
        {
            GdiPlusNative.GdipDisposeImage(bmp);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseBitmapOnly();
        if (_memDc != IntPtr.Zero)
        {
            GdiPlusNative.DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }
    }
}

internal sealed class GdiPlusContext : IDisposable
{
    public IntPtr Handle { get; }
    private readonly IntPtr _bitsPtr;
    private readonly int _pxWidth;
    private readonly int _pxHeight;
    private readonly float _dpiScale;
    private readonly Stack<UiRect?> _clipStack = new(4);
    private UiRect? _activeLogicalClip;

    public GdiPlusContext(IntPtr graphics, IntPtr bitsPtr = default, int pxWidth = 0, int pxHeight = 0, double dpiScale = 1.0)
    {
        Handle = graphics;
        _bitsPtr = bitsPtr;
        _pxWidth = pxWidth;
        _pxHeight = pxHeight;
        _dpiScale = (float)Math.Clamp(dpiScale, 0.5, 4.0);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            GdiPlusNative.GdipDeleteGraphics(Handle);
        }
    }

    public uint SaveState()
    {
        _clipStack.Push(_activeLogicalClip);
        GdiPlusNative.GdipSaveGraphics(Handle, out uint state);
        return state;
    }

    public void RestoreState(uint state)
    {
        _activeLogicalClip = _clipStack.Count > 0 ? _clipStack.Pop() : null;
        GdiPlusNative.GdipRestoreGraphics(Handle, state);
    }

    private void IntersectLogicalClip(float x, float y, float w, float h)
    {
        var rect = new UiRect(x, y, Math.Max(0f, w), Math.Max(0f, h));
        if (_activeLogicalClip is { } prev)
        {
            float nx = Math.Max(prev.X, rect.X);
            float ny = Math.Max(prev.Y, rect.Y);
            float nr = Math.Min(prev.Right, rect.Right);
            float nb = Math.Min(prev.Bottom, rect.Bottom);
            _activeLogicalClip = new UiRect(nx, ny, Math.Max(0f, nr - nx), Math.Max(0f, nb - ny));
        }
        else
        {
            _activeLogicalClip = rect;
        }
    }

    public void SetClipRect(float x, float y, float w, float h)
    {
        IntersectLogicalClip(x, y, w, h);
        GdiPlusNative.GdipSetClipRect(Handle, x, y, Math.Max(0, w), Math.Max(0, h), 1);
    }

    public void SetRoundedClip(float x, float y, float w, float h, float radius)
    {
        IntersectLogicalClip(x, y, w, h);
        IntPtr path = CreateRoundRectPath(x, y, w, h, radius);
        if (path != IntPtr.Zero)
        {
            GdiPlusNative.GdipSetClipPath(Handle, path, 1);
            GdiPlusNative.GdipDeletePath(path);
        }
    }

    public void DrawSoftShadow(float x, float y, float w, float h, float radius)
    {
        FillRoundRect(x - 3f, y + 6f, w + 6f, h + 5f, radius + 3f, UiColor.FromArgb(6, 0, 0, 0));
        FillRoundRect(x - 2f, y + 4.5f, w + 4f, h + 3.5f, radius + 2f, UiColor.FromArgb(11, 0, 0, 0));
        FillRoundRect(x - 1f, y + 3f, w + 2f, h + 2f, radius + 1f, UiColor.FromArgb(16, 0, 0, 0));
        FillRoundRect(x - 0.5f, y + 1.5f, w + 1f, h + 1f, radius + 0.5f, UiColor.FromArgb(22, 0, 0, 0));
        FillRoundRect(x, y + 0.8f, w, h + 0.5f, radius, UiColor.FromArgb(28, 0, 0, 0));
    }

    public void FillRoundRect(float x, float y, float w, float h, float radius, UiColor color)
    {
        if (color.A == 0 || w <= 0 || h <= 0) return;
        IntPtr path = CreateRoundRectPath(x, y, w, h, radius);
        IntPtr brush = GdiPlusNative.GetSolidBrush(color.ToArgb());
        if (path != IntPtr.Zero && brush != IntPtr.Zero)
        {
            GdiPlusNative.GdipFillPath(Handle, brush, path);
        }
        if (path != IntPtr.Zero) GdiPlusNative.GdipDeletePath(path);
    }

    public void DrawRoundRect(float x, float y, float w, float h, float radius, UiColor color, float strokeWidth = 1f)
    {
        if (color.A == 0 || w <= 0 || h <= 0 || strokeWidth <= 0) return;
        IntPtr path = CreateRoundRectPath(x, y, w, h, radius);
        IntPtr pen = GdiPlusNative.CreatePen(color.ToArgb(), strokeWidth, roundCap: true);
        if (path != IntPtr.Zero && pen != IntPtr.Zero)
        {
            GdiPlusNative.GdipDrawPath(Handle, pen, path);
        }
        if (pen != IntPtr.Zero) GdiPlusNative.GdipDeletePen(pen);
        if (path != IntPtr.Zero) GdiPlusNative.GdipDeletePath(path);
    }

    public void FillHorizontalGradient3(
        float x, float y, float w, float h, float radius,
        UiColor left, UiColor mid, UiColor right)
    {
        if (w <= 0 || h <= 0) return;
        var p1 = new GdiPlusNative.PointFStruct { X = x, Y = y };
        var p2 = new GdiPlusNative.PointFStruct { X = x + w, Y = y };
        GdiPlusNative.GdipCreateLineGradient(ref p1, ref p2, left.ToArgb(), right.ToArgb(), 0, out IntPtr brush);
        if (brush == IntPtr.Zero) return;
        try
        {
            Span<uint> colors = [left.ToArgb(), mid.ToArgb(), right.ToArgb()];
            Span<float> pos = [0f, 0.5f, 1f];
            unsafe
            {
                fixed (uint* cp = colors)
                fixed (float* pp = pos)
                {
                    GdiPlusNative.GdipSetLinePresetBlend(brush, (IntPtr)cp, (IntPtr)pp, 3);
                }
            }
            IntPtr path = CreateRoundRectPath(x, y, w, h, radius);
            if (path != IntPtr.Zero)
            {
                GdiPlusNative.GdipFillPath(Handle, brush, path);
                GdiPlusNative.GdipDeletePath(path);
            }
        }
        finally
        {
            GdiPlusNative.GdipDeleteBrush(brush);
        }
    }

    public void FillVerticalGradient2(float x, float y, float w, float h, float radius, UiColor top, UiColor bottom)
    {
        if (w <= 0 || h <= 0) return;
        var p1 = new GdiPlusNative.PointFStruct { X = x, Y = y };
        var p2 = new GdiPlusNative.PointFStruct { X = x, Y = y + h };
        GdiPlusNative.GdipCreateLineGradient(ref p1, ref p2, top.ToArgb(), bottom.ToArgb(), 0, out IntPtr brush);
        if (brush == IntPtr.Zero) return;
        try
        {
            IntPtr path = CreateRoundRectPath(x, y, w, h, radius);
            if (path != IntPtr.Zero)
            {
                GdiPlusNative.GdipFillPath(Handle, brush, path);
                GdiPlusNative.GdipDeletePath(path);
            }
        }
        finally
        {
            GdiPlusNative.GdipDeleteBrush(brush);
        }
    }

    public void FillEllipse(float x, float y, float w, float h, UiColor color)
    {
        if (color.A == 0 || w <= 0 || h <= 0) return;
        IntPtr brush = GdiPlusNative.GetSolidBrush(color.ToArgb());
        if (brush != IntPtr.Zero) GdiPlusNative.GdipFillEllipse(Handle, brush, x, y, w, h);
    }

    public void DrawEllipse(float x, float y, float w, float h, UiColor color, float width = 1f)
    {
        if (color.A == 0 || w <= 0 || h <= 0) return;
        IntPtr pen = GdiPlusNative.CreatePen(color.ToArgb(), width, roundCap: true);
        if (pen != IntPtr.Zero)
        {
            GdiPlusNative.GdipDrawEllipse(Handle, pen, x, y, w, h);
            GdiPlusNative.GdipDeletePen(pen);
        }
    }

    public void DrawArc(float x, float y, float w, float h, float startAngle, float sweepAngle, UiColor color, float width = 3f)
    {
        if (color.A == 0 || w <= 0 || h <= 0 || Math.Abs(sweepAngle) < 0.1f) return;
        IntPtr pen = GdiPlusNative.CreatePen(color.ToArgb(), width, roundCap: true);
        if (pen != IntPtr.Zero)
        {
            GdiPlusNative.GdipDrawArc(Handle, pen, x, y, w, h, startAngle, sweepAngle);
            GdiPlusNative.GdipDeletePen(pen);
        }
    }

    public void DrawLine(float x1, float y1, float x2, float y2, UiColor color, float width = 1f)
    {
        if (color.A == 0 || width <= 0) return;
        IntPtr pen = GdiPlusNative.CreatePen(color.ToArgb(), width, roundCap: true);
        if (pen != IntPtr.Zero)
        {
            GdiPlusNative.GdipDrawLine(Handle, pen, x1, y1, x2, y2);
            GdiPlusNative.GdipDeletePen(pen);
        }
    }

    public unsafe void DrawText(
        string text,
        float x,
        float y,
        float w,
        float h,
        float fontSize,
        UiColor color,
        bool bold = false,
        int hAlign = 0, // 0=Near, 1=Center, 2=Far
        int vAlign = 1, // 0=Near, 1=Center, 2=Far
        bool wrap = false,
        bool ellipsis = true,
        bool italic = false)
    {
        if (string.IsNullOrEmpty(text) || color.A == 0 || w <= 0 || h <= 0) return;

        // Native ClearType DIB path: renders sharp Windows ClearType without GPU/DirectX dependencies.
        if (_bitsPtr != IntPtr.Zero && _pxWidth > 0 && _pxHeight > 0)
        {
            float cL = x;
            float cT = y;
            float cR = x + w;
            float cB = y + h;
            if (_activeLogicalClip is { } clip)
            {
                cL = Math.Max(cL, clip.X);
                cT = Math.Max(cT, clip.Y);
                cR = Math.Min(cR, clip.Right);
                cB = Math.Min(cB, clip.Bottom);
            }
            if (cR <= cL || cB <= cT) return;

            int clipPxL = Math.Clamp((int)MathF.Floor(cL * _dpiScale), 0, _pxWidth);
            int clipPxT = Math.Clamp((int)MathF.Floor(cT * _dpiScale), 0, _pxHeight);
            int clipPxR = Math.Clamp((int)MathF.Ceiling(cR * _dpiScale), 0, _pxWidth);
            int clipPxB = Math.Clamp((int)MathF.Ceiling(cB * _dpiScale), 0, _pxHeight);
            int boxW = clipPxR - clipPxL;
            int boxH = clipPxB - clipPxT;
            if (boxW <= 0 || boxH <= 0) return;

            int pxCount = boxW * boxH;
            byte[] savedAlpha = ArrayPool<byte>.Shared.Rent(pxCount);
            uint* dib = (uint*)_bitsPtr;
            int idx = 0;
            for (int py = clipPxT; py < clipPxB; py++)
            {
                uint* row = dib + py * _pxWidth + clipPxL;
                for (int px = 0; px < boxW; px++)
                {
                    savedAlpha[idx++] = (byte)(row[px] >> 24);
                }
            }

            UiColor effective = color;
            if (effective.A < 255)
            {
                int sampleX = clipPxL + boxW / 2;
                int sampleY = clipPxT + boxH / 2;
                uint bgPx = dib[sampleY * _pxWidth + sampleX];
                byte bgA = (byte)(bgPx >> 24);
                if (bgA == 255)
                {
                    byte bgR = (byte)((bgPx >> 16) & 0xFF);
                    byte bgG = (byte)((bgPx >> 8) & 0xFF);
                    byte bgB = (byte)(bgPx & 0xFF);
                    double a = effective.A / 255.0;
                    effective = UiColor.FromRgb(
                        (byte)Math.Clamp(Math.Round(bgR + (effective.R - bgR) * a), 0, 255),
                        (byte)Math.Clamp(Math.Round(bgG + (effective.G - bgG) * a), 0, 255),
                        (byte)Math.Clamp(Math.Round(bgB + (effective.B - bgB) * a), 0, 255));
                }
            }

            IntPtr hdc = IntPtr.Zero;
            int savedDc = 0;
            try
            {
                if (GdiPlusNative.GdipGetDC(Handle, out hdc) == 0 && hdc != IntPtr.Zero)
                {
                    savedDc = GdiPlusNative.SaveDC(hdc);
                    GdiPlusNative.IntersectClipRect(hdc, clipPxL, clipPxT, clipPxR, clipPxB);
                    IntPtr hFont = GdiPlusNative.GetGdiClearTypeFont(fontSize * _dpiScale, bold, italic);
                    if (hFont != IntPtr.Zero) GdiPlusNative.SelectObject(hdc, hFont);
                    GdiPlusNative.SetBkMode(hdc, 1 /* TRANSPARENT */);
                    GdiPlusNative.SetTextColor(hdc, effective.ToColorRef());

                    var rc = new GdiPlusNative.RectIntStruct
                    {
                        X = (int)MathF.Round(x * _dpiScale),
                        Y = (int)MathF.Round(y * _dpiScale),
                        Width = (int)MathF.Round((x + w) * _dpiScale),
                        Height = (int)MathF.Round((y + h) * _dpiScale)
                    };
                    uint dtFlags = GdiPlusNative.BuildDrawTextFlags(hAlign, vAlign, wrap, ellipsis);
                    GdiPlusNative.DrawTextW(hdc, text, text.Length, ref rc, dtFlags);
                    GdiPlusNative.RestoreDC(hdc, savedDc);
                    savedDc = 0;
                }
            }
            finally
            {
                if (hdc != IntPtr.Zero)
                {
                    if (savedDc != 0) GdiPlusNative.RestoreDC(hdc, savedDc);
                    GdiPlusNative.GdipReleaseDC(Handle, hdc);
                }
            }

            idx = 0;
            for (int py = clipPxT; py < clipPxB; py++)
            {
                uint* row = dib + py * _pxWidth + clipPxL;
                for (int px = 0; px < boxW; px++)
                {
                    byte a0 = savedAlpha[idx++];
                    if (a0 == 255)
                    {
                        row[px] |= 0xFF000000u;
                    }
                    else if (a0 == 0)
                    {
                        row[px] = 0u;
                    }
                    else
                    {
                        uint p = row[px];
                        uint r = Math.Min((p >> 16) & 0xFFu, a0);
                        uint gCh = Math.Min((p >> 8) & 0xFFu, a0);
                        uint bCh = Math.Min(p & 0xFFu, a0);
                        row[px] = ((uint)a0 << 24) | (r << 16) | (gCh << 8) | bCh;
                    }
                }
            }
            ArrayPool<byte>.Shared.Return(savedAlpha);
            return;
        }

        IntPtr font = GdiPlusNative.GetFont(fontSize, bold, italic);
        IntPtr fmt = GdiPlusNative.GetStringFormat(hAlign, vAlign, wrap, ellipsis);
        IntPtr brush = GdiPlusNative.GetSolidBrush(color.ToArgb());
        if (font != IntPtr.Zero && fmt != IntPtr.Zero && brush != IntPtr.Zero)
        {
            var rect = new GdiPlusNative.RectFStruct { X = x, Y = y, Width = w, Height = h };
            GdiPlusNative.GdipDrawString(Handle, text, text.Length, font, ref rect, fmt, brush);
        }
    }

    public (float Width, float Height) MeasureText(string text, float fontSize, float maxWidth = 1000f, bool bold = false, bool wrap = false)
    {
        if (string.IsNullOrEmpty(text)) return (0f, fontSize * 1.35f);
        if (_bitsPtr != IntPtr.Zero)
        {
            return GdiPlusNative.MeasureGdiClearTypeText(text, fontSize * _dpiScale, maxWidth * _dpiScale, bold, wrap, _dpiScale);
        }
        IntPtr font = GdiPlusNative.GetFont(fontSize, bold, italic: false);
        IntPtr fmt = GdiPlusNative.GetStringFormat(0, 0, wrap, ellipsis: false);
        if (font == IntPtr.Zero || fmt == IntPtr.Zero) return (0f, fontSize * 1.35f);
        var layout = new GdiPlusNative.RectFStruct { X = 0, Y = 0, Width = Math.Max(1f, maxWidth), Height = 2000f };
        GdiPlusNative.GdipMeasureString(Handle, text, text.Length, font, ref layout, fmt, out var box, out _, out _);
        return (box.Width, box.Height);
    }

    public void DrawThumbnail(GdiPlusThumbnail? thumb, float x, float y, float w, float h, float cornerRadius = 4f)
    {
        if (thumb == null) return;
        IntPtr bmp = thumb.GetBitmapHandle();
        if (bmp == IntPtr.Zero) return;

        uint state = SaveState();
        if (cornerRadius > 0.5f) SetRoundedClip(x, y, w, h, cornerRadius);
        GdiPlusNative.GdipDrawImageRect(Handle, bmp, x, y, w, h);
        RestoreState(state);
    }

    public void DrawGlyph(VectorGlyph glyph, float x, float y, float size, UiColor color)
    {
        if (glyph == VectorGlyph.None || color.A == 0 || size <= 0) return;

        float s = size / 24f;
        uint c = color.ToArgb();
        switch (glyph)
        {
            case VectorGlyph.Play:
                FillPoly(c, x + 8f * s, y + 5f * s, x + 19f * s, y + 12f * s, x + 8f * s, y + 19f * s);
                break;

            case VectorGlyph.Pause:
                FillRoundRect(x + 6f * s, y + 5f * s, 4f * s, 14f * s, 1f * s, color);
                FillRoundRect(x + 14f * s, y + 5f * s, 4f * s, 14f * s, 1f * s, color);
                break;

            case VectorGlyph.Prev:
                FillRoundRect(x + 5.5f * s, y + 6f * s, 2.2f * s, 12f * s, 0.5f, color);
                FillPoly(c, x + 9.5f * s, y + 12f * s, x + 18f * s, y + 6f * s, x + 18f * s, y + 18f * s);
                break;

            case VectorGlyph.Next:
                FillRoundRect(x + 16.3f * s, y + 6f * s, 2.2f * s, 12f * s, 0.5f, color);
                FillPoly(c, x + 6f * s, y + 6f * s, x + 14.5f * s, y + 12f * s, x + 6f * s, y + 18f * s);
                break;

            case VectorGlyph.Close:
                DrawLine(x + 6f * s, y + 6f * s, x + 18f * s, y + 18f * s, color, Math.Max(1.3f, 2.1f * s));
                DrawLine(x + 18f * s, y + 6f * s, x + 6f * s, y + 18f * s, color, Math.Max(1.3f, 2.1f * s));
                break;

            case VectorGlyph.Check:
                DrawLine(x + 5.5f * s, y + 12.5f * s, x + 10f * s, y + 17f * s, color, Math.Max(1.5f, 2.2f * s));
                DrawLine(x + 10f * s, y + 17f * s, x + 18.5f * s, y + 7f * s, color, Math.Max(1.5f, 2.2f * s));
                break;

            case VectorGlyph.ChevronLeft:
                DrawLine(x + 15f * s, y + 6.5f * s, x + 9f * s, y + 12f * s, color, Math.Max(1.3f, 2.1f * s));
                DrawLine(x + 9f * s, y + 12f * s, x + 15f * s, y + 17.5f * s, color, Math.Max(1.3f, 2.1f * s));
                break;

            case VectorGlyph.ChevronRight:
                DrawLine(x + 9f * s, y + 6.5f * s, x + 15f * s, y + 12f * s, color, Math.Max(1.3f, 2.1f * s));
                DrawLine(x + 15f * s, y + 12f * s, x + 9f * s, y + 17.5f * s, color, Math.Max(1.3f, 2.1f * s));
                break;

            case VectorGlyph.Collapse:
                DrawLine(x + 6.5f * s, y + 14.5f * s, x + 12f * s, y + 9f * s, color, Math.Max(1.3f, 2.1f * s));
                DrawLine(x + 12f * s, y + 9f * s, x + 17.5f * s, y + 14.5f * s, color, Math.Max(1.3f, 2.1f * s));
                break;

            case VectorGlyph.Swap:
                DrawLine(x + 6f * s, y + 8.5f * s, x + 18f * s, y + 8.5f * s, color, Math.Max(1.2f, 1.8f * s));
                DrawLine(x + 15f * s, y + 5.5f * s, x + 18.5f * s, y + 8.5f * s, color, Math.Max(1.2f, 1.8f * s));
                DrawLine(x + 15f * s, y + 11.5f * s, x + 18.5f * s, y + 8.5f * s, color, Math.Max(1.2f, 1.8f * s));
                DrawLine(x + 6f * s, y + 15.5f * s, x + 18f * s, y + 15.5f * s, color, Math.Max(1.2f, 1.8f * s));
                DrawLine(x + 9f * s, y + 12.5f * s, x + 5.5f * s, y + 15.5f * s, color, Math.Max(1.2f, 1.8f * s));
                DrawLine(x + 9f * s, y + 18.5f * s, x + 5.5f * s, y + 15.5f * s, color, Math.Max(1.2f, 1.8f * s));
                break;

            case VectorGlyph.Pin:
                FillRoundRect(x + 8f * s, y + 3.5f * s, 8f * s, 2.4f * s, 1f, color);
                FillRoundRect(x + 9f * s, y + 5.5f * s, 6f * s, 6.5f * s, 1f, color);
                FillRoundRect(x + 6.5f * s, y + 12f * s, 11f * s, 2.5f * s, 1f, color);
                FillRoundRect(x + 11f * s, y + 14.5f * s, 2f * s, 6.5f * s, 1f, color);
                break;

            case VectorGlyph.Headphones:
                DrawArc(x + 4f * s, y + 4f * s, 16f * s, 16f * s, 180f, 180f, color, Math.Max(1.4f, 2.2f * s));
                FillRoundRect(x + 3.2f * s, y + 12f * s, 4f * s, 7.5f * s, 1.5f * s, color);
                FillRoundRect(x + 16.8f * s, y + 12f * s, 4f * s, 7.5f * s, 1.5f * s, color);
                break;

            case VectorGlyph.Bluetooth:
                DrawLine(x + 12f * s, y + 3f * s, x + 12f * s, y + 21f * s, color, Math.Max(1.3f, 1.9f * s));
                DrawLine(x + 12f * s, y + 3f * s, x + 17.5f * s, y + 8f * s, color, Math.Max(1.3f, 1.9f * s));
                DrawLine(x + 17.5f * s, y + 8f * s, x + 6.5f * s, y + 16.5f * s, color, Math.Max(1.3f, 1.9f * s));
                DrawLine(x + 12f * s, y + 21f * s, x + 17.5f * s, y + 16f * s, color, Math.Max(1.3f, 1.9f * s));
                DrawLine(x + 17.5f * s, y + 16f * s, x + 6.5f * s, y + 7.5f * s, color, Math.Max(1.3f, 1.9f * s));
                break;

            case VectorGlyph.Speaker:
                FillRoundRect(x + 3.5f * s, y + 9f * s, 4f * s, 6f * s, 0.8f * s, color);
                FillPoly(c, x + 7f * s, y + 9f * s, x + 12.5f * s, y + 4.5f * s, x + 12.5f * s, y + 19.5f * s, x + 7f * s, y + 15f * s);
                DrawArc(x + 12f * s, y + 8f * s, 6f * s, 8f * s, -55f, 110f, color, Math.Max(1.2f, 1.8f * s));
                DrawArc(x + 13f * s, y + 5f * s, 8.5f * s, 14f * s, -55f, 110f, color, Math.Max(1.2f, 1.8f * s));
                break;

            case VectorGlyph.SpeakerMuted:
                FillRoundRect(x + 3.5f * s, y + 9f * s, 4f * s, 6f * s, 0.8f * s, color);
                FillPoly(c, x + 7f * s, y + 9f * s, x + 12.5f * s, y + 4.5f * s, x + 12.5f * s, y + 19.5f * s, x + 7f * s, y + 15f * s);
                DrawLine(x + 15.5f * s, y + 9f * s, x + 20.5f * s, y + 15f * s, color, Math.Max(1.3f, 1.9f * s));
                DrawLine(x + 20.5f * s, y + 9f * s, x + 15.5f * s, y + 15f * s, color, Math.Max(1.3f, 1.9f * s));
                break;

            case VectorGlyph.Mic:
                DrawRoundRect(x + 9f * s, y + 3f * s, 6f * s, 10.5f * s, 3f * s, color, Math.Max(1.3f, 1.9f * s));
                DrawArc(x + 6f * s, y + 7.5f * s, 12f * s, 9.5f * s, 0f, 180f, color, Math.Max(1.3f, 1.9f * s));
                DrawLine(x + 12f * s, y + 17f * s, x + 12f * s, y + 21f * s, color, Math.Max(1.3f, 1.9f * s));
                DrawLine(x + 8.5f * s, y + 21f * s, x + 15.5f * s, y + 21f * s, color, Math.Max(1.3f, 1.9f * s));
                break;

            case VectorGlyph.Music:
                FillEllipse(x + 5f * s, y + 14.5f * s, 5.5f * s, 4.5f * s, color);
                FillEllipse(x + 13.5f * s, y + 12.5f * s, 5.5f * s, 4.5f * s, color);
                DrawLine(x + 10f * s, y + 16.5f * s, x + 10f * s, y + 5.5f * s, color, Math.Max(1.3f, 2f * s));
                DrawLine(x + 18.5f * s, y + 14.5f * s, x + 18.5f * s, y + 4f * s, color, Math.Max(1.3f, 2f * s));
                DrawLine(x + 10f * s, y + 5.8f * s, x + 18.5f * s, y + 4.3f * s, color, Math.Max(1.5f, 2.5f * s));
                break;

            case VectorGlyph.Bolt:
                FillPoly(c, x + 13.5f * s, y + 3f * s, x + 7f * s, y + 13f * s, x + 12f * s, y + 13f * s, x + 10.5f * s, y + 21f * s, x + 17f * s, y + 10.5f * s, x + 12f * s, y + 10.5f * s);
                break;

            case VectorGlyph.Laptop:
                DrawRoundRect(x + 4f * s, y + 5f * s, 16f * s, 11f * s, 1.5f * s, color, Math.Max(1.2f, 1.8f * s));
                FillRoundRect(x + 2f * s, y + 17.5f * s, 20f * s, 2f * s, 1f * s, color);
                break;

            case VectorGlyph.Chip:
                DrawRoundRect(x + 6f * s, y + 6f * s, 12f * s, 12f * s, 2f * s, color, Math.Max(1.2f, 1.8f * s));
                FillRoundRect(x + 9.5f * s, y + 9.5f * s, 5f * s, 5f * s, 1f * s, color);
                DrawLine(x + 9f * s, y + 3.5f * s, x + 9f * s, y + 6f * s, color, Math.Max(1.2f, 1.6f * s));
                DrawLine(x + 15f * s, y + 3.5f * s, x + 15f * s, y + 6f * s, color, Math.Max(1.2f, 1.6f * s));
                DrawLine(x + 9f * s, y + 18f * s, x + 9f * s, y + 20.5f * s, color, Math.Max(1.2f, 1.6f * s));
                DrawLine(x + 15f * s, y + 18f * s, x + 15f * s, y + 20.5f * s, color, Math.Max(1.2f, 1.6f * s));
                break;

            case VectorGlyph.Settings:
                DrawEllipse(x + 5f * s, y + 5f * s, 14f * s, 14f * s, color, Math.Max(1.4f, 2.2f * s));
                DrawEllipse(x + 9f * s, y + 9f * s, 6f * s, 6f * s, color, Math.Max(1.2f, 1.7f * s));
                break;

            case VectorGlyph.Refresh:
                DrawArc(x + 4.5f * s, y + 4.5f * s, 15f * s, 15f * s, 25f, 290f, color, Math.Max(1.3f, 2f * s));
                FillPoly(c, x + 19.5f * s, y + 4.5f * s, x + 19.5f * s, y + 10.5f * s, x + 13.5f * s, y + 10.5f * s);
                break;

            case VectorGlyph.Moon:
                DrawArc(x + 5f * s, y + 4.5f * s, 14f * s, 14f * s, 100f, 220f, color, Math.Max(1.3f, 2.1f * s));
                DrawArc(x + 9f * s, y + 4.5f * s, 11f * s, 11.5f * s, 120f, 170f, color, Math.Max(1.1f, 1.7f * s));
                break;

            case VectorGlyph.Search:
                DrawEllipse(x + 4.5f * s, y + 4.5f * s, 11f * s, 11f * s, color, Math.Max(1.3f, 1.9f * s));
                DrawLine(x + 14f * s, y + 14f * s, x + 19.5f * s, y + 19.5f * s, color, Math.Max(1.4f, 2.1f * s));
                break;

            case VectorGlyph.Mirror:
                DrawLine(x + 4f * s, y + 12f * s, x + 19f * s, y + 12f * s, color, Math.Max(1.4f, 2.1f * s));
                FillPoly(c, x + 14f * s, y + 7f * s, x + 20.5f * s, y + 12f * s, x + 14f * s, y + 17f * s);
                break;
        }
    }

    private void FillPoly(uint argb, params float[] coords)
    {
        int count = coords.Length / 2;
        if (count < 3) return;
        IntPtr brush = GdiPlusNative.GetSolidBrush(argb);
        if (brush == IntPtr.Zero) return;
        Span<GdiPlusNative.PointFStruct> pts = count <= 16 ? stackalloc GdiPlusNative.PointFStruct[count] : new GdiPlusNative.PointFStruct[count];
        for (int i = 0; i < count; i++)
        {
            pts[i] = new GdiPlusNative.PointFStruct { X = coords[i * 2], Y = coords[i * 2 + 1] };
        }
        unsafe
        {
            fixed (GdiPlusNative.PointFStruct* ptr = pts)
            {
                GdiPlusNative.GdipFillPolygon(Handle, brush, (IntPtr)ptr, count, 0);
            }
        }
    }

    private static IntPtr CreateRoundRectPath(float x, float y, float w, float h, float r)
    {
        GdiPlusNative.GdipCreatePath(0, out IntPtr path);
        if (path == IntPtr.Zero) return IntPtr.Zero;

        float radius = Math.Clamp(r, 0f, Math.Min(w, h) * 0.5f);
        if (radius <= 0.25f)
        {
            GdiPlusNative.GdipAddPathRectangle(path, x, y, w, h);
            return path;
        }

        float d = radius * 2f;
        GdiPlusNative.GdipStartPathFigure(path);
        GdiPlusNative.GdipAddPathArc(path, x, y, d, d, 180f, 90f);
        GdiPlusNative.GdipAddPathArc(path, x + w - d, y, d, d, 270f, 90f);
        GdiPlusNative.GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0f, 90f);
        GdiPlusNative.GdipAddPathArc(path, x, y + h - d, d, d, 90f, 90f);
        GdiPlusNative.GdipClosePathFigure(path);
        return path;
    }
}

internal static class GdiPlusNative
{
    private const int PixelFormat32bppArgb = 0x26200A;
    private const int ImageLockModeRead = 1;

    private static IntPtr _token;
    private static readonly object InitLock = new();
    private static IntPtr _fontFamily;
    private static IntPtr _reusableBrush;
    private static IntPtr _measureDc;
    private static string _gdiFontFace = "Segoe UI";
    private static readonly Dictionary<(int SizeTenths, bool Bold, bool Italic), IntPtr> FontCache = new();
    private static readonly Dictionary<(int PxHeight, bool Bold, bool Italic), IntPtr> GdiFontCache = new();
    private static readonly Dictionary<(int H, int V, bool Wrap, bool Ellipsis), IntPtr> FormatCache = new();

    public static void EnsureStarted()
    {
        if (_token != IntPtr.Zero) return;
        lock (InitLock)
        {
            if (_token != IntPtr.Zero) return;
            var input = new GdiplusStartupInput { GdiplusVersion = 1 };
            GdiplusStartup(out _token, ref input, IntPtr.Zero);

            GdipCreateFontFamilyFromName("Segoe UI Variable Text", IntPtr.Zero, out _fontFamily);
            if (_fontFamily != IntPtr.Zero)
            {
                _gdiFontFace = "Segoe UI Variable Text";
            }
            else
            {
                GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out _fontFamily);
                _gdiFontFace = "Segoe UI";
            }
            if (_fontFamily == IntPtr.Zero)
            {
                GdipGetGenericFontFamilySansSerif(out _fontFamily);
            }

            GdipCreateSolidFill(0xFFFFFFFF, out _reusableBrush);
            IntPtr refDc = GetDC(IntPtr.Zero);
            _measureDc = CreateCompatibleDC(refDc);
            if (refDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, refDc);
        }
    }

    public static IntPtr GetGdiClearTypeFont(float pxSize, bool bold, bool italic)
    {
        EnsureStarted();
        int pxHeight = Math.Max(8, (int)Math.Round(pxSize));
        var key = (pxHeight, bold, italic);
        if (GdiFontCache.TryGetValue(key, out IntPtr existing)) return existing;

        int weight = bold ? 600 : 400; // SemiBold / Regular
        IntPtr hFont = CreateFontW(
            -pxHeight,
            0, 0, 0,
            weight,
            italic ? 1u : 0u,
            0, 0,
            1 /* DEFAULT_CHARSET */,
            0 /* OUT_DEFAULT_PRECIS */,
            0 /* CLIP_DEFAULT_PRECIS */,
            5 /* CLEARTYPE_QUALITY */,
            0 /* DEFAULT_PITCH | FF_DONTCARE */,
            _gdiFontFace);
        if (hFont == IntPtr.Zero)
        {
            hFont = CreateFontW(-pxHeight, 0, 0, 0, weight, italic ? 1u : 0u, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        }
        GdiFontCache[key] = hFont;
        return hFont;
    }

    public static uint BuildDrawTextFlags(int hAlign, int vAlign, bool wrap, bool ellipsis)
    {
        uint flags = 0x00000800 /* DT_NOPREFIX */;
        flags |= hAlign switch
        {
            1 => 0x00000001u /* DT_CENTER */,
            2 => 0x00000002u /* DT_RIGHT */,
            _ => 0x00000000u /* DT_LEFT */
        };
        if (wrap)
        {
            flags |= 0x00000010u /* DT_WORDBREAK */;
            if (ellipsis) flags |= 0x00040000u /* DT_WORD_ELLIPSIS */;
        }
        else
        {
            flags |= 0x00000020u /* DT_SINGLELINE */;
            flags |= vAlign switch
            {
                0 => 0x00000000u /* DT_TOP */,
                2 => 0x00000008u /* DT_BOTTOM */,
                _ => 0x00000004u /* DT_VCENTER */
            };
            if (ellipsis) flags |= 0x00008000u /* DT_END_ELLIPSIS */;
        }
        return flags;
    }

    public static (float Width, float Height) MeasureGdiClearTypeText(
        string text, float scaledPxSize, float scaledMaxW, bool bold, bool wrap, float dpiScale)
    {
        EnsureStarted();
        if (_measureDc == IntPtr.Zero) return (0f, scaledPxSize * 1.35f / dpiScale);
        IntPtr hFont = GetGdiClearTypeFont(scaledPxSize, bold, italic: false);
        IntPtr old = hFont != IntPtr.Zero ? SelectObject(_measureDc, hFont) : IntPtr.Zero;
        try
        {
            var rc = new RectIntStruct
            {
                X = 0,
                Y = 0,
                Width = Math.Max(1, (int)Math.Ceiling(scaledMaxW)),
                Height = 2000
            };
            uint flags = 0x00000400u /* DT_CALCRECT */ | 0x00000800u /* DT_NOPREFIX */ |
                         (wrap ? 0x00000010u : 0x00000020u);
            DrawTextW(_measureDc, text, text.Length, ref rc, flags);
            return ((rc.Width - rc.X) / dpiScale, (rc.Height - rc.Y) / dpiScale);
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(_measureDc, old);
        }
    }

    public static IntPtr GetSolidBrush(uint argb)
    {
        EnsureStarted();
        if (_reusableBrush != IntPtr.Zero)
        {
            GdipSetSolidFillColor(_reusableBrush, argb);
        }
        return _reusableBrush;
    }

    public static IntPtr CreatePen(uint argb, float width, bool roundCap = true)
    {
        EnsureStarted();
        GdipCreatePen1(argb, width, 2 /* UnitPixel */, out IntPtr pen);
        if (pen != IntPtr.Zero && roundCap)
        {
            GdipSetPenLineCap197819(pen, 2, 2, 2); // LineCapRound
        }
        return pen;
    }

    public static IntPtr GetFont(float pxSize, bool bold, bool italic)
    {
        EnsureStarted();
        int keyTenths = Math.Max(60, (int)Math.Round(pxSize * 10f));
        var key = (keyTenths, bold, italic);
        if (FontCache.TryGetValue(key, out IntPtr existing)) return existing;

        int style = (bold ? 1 : 0) | (italic ? 2 : 0);
        GdipCreateFont(_fontFamily, keyTenths / 10f, style, 2 /* UnitPixel */, out IntPtr font);
        FontCache[key] = font;
        return font;
    }

    public static IntPtr GetStringFormat(int hAlign, int vAlign, bool wrap, bool ellipsis)
    {
        EnsureStarted();
        var key = (hAlign, vAlign, wrap, ellipsis);
        if (FormatCache.TryGetValue(key, out IntPtr existing)) return existing;

        int flags = wrap ? 0 : 0x00001000 /* StringFormatFlagsNoWrap */;
        GdipCreateStringFormat(flags, 0, out IntPtr fmt);
        if (fmt != IntPtr.Zero)
        {
            GdipSetStringFormatAlign(fmt, hAlign);
            GdipSetStringFormatLineAlign(fmt, vAlign);
            GdiPlusNative.GdipSetStringFormatTrimming(fmt, ellipsis ? 3 /* EllipsisCharacter */ : 0);
        }
        FormatCache[key] = fmt;
        return fmt;
    }

    /// <summary>Decodes encoded album-art bytes at <= maxWidth px into a cached GDI+ bitmap and BGRA32 buffer.</summary>
    public static GdiPlusThumbnail? DecodeThumbnail(byte[] encodedBytes, int maxWidth = 64)
    {
        if (encodedBytes == null || encodedBytes.Length == 0) return null;
        EnsureStarted();

        IntPtr stream = SHCreateMemStream(encodedBytes, (uint)encodedBytes.Length);
        if (stream == IntPtr.Zero) return null;

        IntPtr srcBmp = IntPtr.Zero;
        IntPtr scaledBmp = IntPtr.Zero;
        IntPtr gfx = IntPtr.Zero;
        try
        {
            if (GdipCreateBitmapFromStream(stream, out srcBmp) != 0 || srcBmp == IntPtr.Zero)
                return null;

            GdipGetImageWidth(srcBmp, out uint rawW);
            GdipGetImageHeight(srcBmp, out uint rawH);
            if (rawW == 0 || rawH == 0) return null;

            int tw = (int)Math.Min(rawW, maxWidth);
            int th = Math.Max(1, (int)Math.Round(rawH * (tw / (double)rawW)));

            if (GdipCreateBitmapFromScan0(tw, th, tw * 4, PixelFormat32bppArgb, IntPtr.Zero, out scaledBmp) != 0 || scaledBmp == IntPtr.Zero)
                return null;

            GdipGetImageGraphicsContext(scaledBmp, out gfx);
            if (gfx != IntPtr.Zero)
            {
                GdipSetInterpolationMode(gfx, 7);
                GdipDrawImageRect(gfx, srcBmp, 0f, 0f, tw, th);
                GdipDeleteGraphics(gfx);
                gfx = IntPtr.Zero;
            }

            var lockRect = new RectIntStruct { X = 0, Y = 0, Width = tw, Height = th };
            var bmpData = new BitmapDataStruct();
            if (GdipBitmapLockBits(scaledBmp, ref lockRect, ImageLockModeRead, PixelFormat32bppArgb, ref bmpData) != 0)
            {
                return null;
            }

            byte[] pixels = new byte[tw * th * 4];
            try
            {
                int rowBytes = tw * 4;
                for (int y = 0; y < th; y++)
                {
                    IntPtr rowPtr = bmpData.Scan0 + y * bmpData.Stride;
                    Marshal.Copy(rowPtr, pixels, y * rowBytes, rowBytes);
                }
            }
            finally
            {
                GdipBitmapUnlockBits(scaledBmp, ref bmpData);
            }

            IntPtr resultBmp = scaledBmp;
            scaledBmp = IntPtr.Zero; // Owned by GdiPlusThumbnail
            return new GdiPlusThumbnail(tw, th, pixels, resultBmp);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (gfx != IntPtr.Zero) GdipDeleteGraphics(gfx);
            if (scaledBmp != IntPtr.Zero) GdipDisposeImage(scaledBmp);
            if (srcBmp != IntPtr.Zero) GdipDisposeImage(srcBmp);
            Marshal.Release(stream);
        }
    }

    /// <summary>Creates a 32x32 ARGB Win32 HICON drawn directly with GDI+ (replaces WPF DrawingVisual/RenderTargetBitmap).</summary>
    public static IntPtr CreateIconFromDrawer(int width, int height, Action<GdiPlusContext> draw)
    {
        EnsureStarted();
        IntPtr hdc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(hdc);
        IntPtr hColor = IntPtr.Zero;
        IntPtr oldBmp = IntPtr.Zero;
        IntPtr hMask = IntPtr.Zero;
        try
        {
            var bmi = new BitmapInfoHeader
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            hColor = CreateDIBSection(hdc, ref bmi, 0, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (hColor == IntPtr.Zero || bitsPtr == IntPtr.Zero) return IntPtr.Zero;
            unsafe { NativeMemory.Clear((void*)bitsPtr, (nuint)(width * height * 4)); }

            oldBmp = SelectObject(memDc, hColor);
            GdipCreateFromHDC(memDc, out IntPtr gfx);
            GdipSetSmoothingMode(gfx, 4);
            GdipSetTextRenderingHint(gfx, 3);
            GdipSetPixelOffsetMode(gfx, 4);
            using (var ctx = new GdiPlusContext(gfx))
            {
                draw(ctx);
            }

            SelectObject(memDc, oldBmp);
            oldBmp = IntPtr.Zero;

            byte[] maskBytes = new byte[((width + 15) / 16) * 2 * height];
            IntPtr maskPtr = Marshal.AllocHGlobal(maskBytes.Length);
            try
            {
                Marshal.Copy(maskBytes, 0, maskPtr, maskBytes.Length);
                hMask = CreateBitmap(width, height, 1, 1, maskPtr);
            }
            finally
            {
                Marshal.FreeHGlobal(maskPtr);
            }

            if (hMask == IntPtr.Zero) return IntPtr.Zero;
            var ii = new IconInfo { fIcon = true, hbmMask = hMask, hbmColor = hColor };
            return CreateIconIndirect(ref ii);
        }
        finally
        {
            if (memDc != IntPtr.Zero && oldBmp != IntPtr.Zero) SelectObject(memDc, oldBmp);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);
            if (hColor != IntPtr.Zero) DeleteObject(hColor);
            if (hMask != IntPtr.Zero) DeleteObject(hMask);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public IntPtr DebugEventCallback;
        [MarshalAs(UnmanagedType.Bool)]
        public bool SuppressBackgroundThread;
        [MarshalAs(UnmanagedType.Bool)]
        public bool SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PointFStruct { public float X; public float Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RectFStruct { public float X; public float Y; public float Width; public float Height; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RectIntStruct { public int X; public int Y; public int Width; public int Height; }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapDataStruct
    {
        public uint Width;
        public uint Height;
        public int Stride;
        public int PixelFormat;
        public IntPtr Scan0;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PointStruct { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct SizeStruct { public int cx; public int cy; }

    [StructLayout(LayoutKind.Sequential)]
    public struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("gdiplus.dll")]
    private static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);

    [DllImport("gdiplus.dll")]
    public static extern int GdipCreateFromHDC(IntPtr hdc, out IntPtr graphics);

    [DllImport("gdiplus.dll")]
    public static extern int GdipDeleteGraphics(IntPtr graphics);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSaveGraphics(IntPtr graphics, out uint state);

    [DllImport("gdiplus.dll")]
    public static extern int GdipRestoreGraphics(IntPtr graphics, uint state);

    [DllImport("gdiplus.dll")]
    public static extern int GdipScaleWorldTransform(IntPtr graphics, float sx, float sy, int order);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetSmoothingMode(IntPtr graphics, int smoothingMode);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetTextRenderingHint(IntPtr graphics, int hint);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetPixelOffsetMode(IntPtr graphics, int mode);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetInterpolationMode(IntPtr graphics, int mode);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetClipRect(IntPtr graphics, float x, float y, float width, float height, int combineMode);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetClipPath(IntPtr graphics, IntPtr path, int combineMode);

    [DllImport("gdiplus.dll")]
    public static extern int GdipCreateSolidFill(uint color, out IntPtr brush);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetSolidFillColor(IntPtr brush, uint color);

    [DllImport("gdiplus.dll", EntryPoint = "GdipCreateLineBrush")]
    public static extern int GdipCreateLineGradient(ref PointFStruct point1, ref PointFStruct point2, uint color1, uint color2, int wrapMode, out IntPtr lineGradient);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetLinePresetBlend(IntPtr brush, IntPtr blend, IntPtr positions, int count);

    [DllImport("gdiplus.dll")]
    public static extern int GdipDeleteBrush(IntPtr brush);

    [DllImport("gdiplus.dll")]
    public static extern int GdipCreatePen1(uint color, float width, int unit, out IntPtr pen);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetPenLineCap197819(IntPtr pen, int startCap, int endCap, int dashCap);

    [DllImport("gdiplus.dll")]
    public static extern int GdipDeletePen(IntPtr pen);

    [DllImport("gdiplus.dll")]
    public static extern int GdipCreatePath(int brushMode, out IntPtr path);

    [DllImport("gdiplus.dll")]
    public static extern int GdipDeletePath(IntPtr path);

    [DllImport("gdiplus.dll")]
    public static extern int GdipStartPathFigure(IntPtr path);

    [DllImport("gdiplus.dll")]
    public static extern int GdipClosePathFigure(IntPtr path);

    [DllImport("gdiplus.dll")]
    public static extern int GdipAddPathArc(IntPtr path, float x, float y, float width, float height, float startAngle, float sweepAngle);

    [DllImport("gdiplus.dll")]
    public static extern int GdipAddPathRectangle(IntPtr path, float x, float y, float width, float height);

    [DllImport("gdiplus.dll")]
    public static extern int GdipFillPath(IntPtr graphics, IntPtr brush, IntPtr path);

    [DllImport("gdiplus.dll")]
    public static extern int GdipDrawPath(IntPtr graphics, IntPtr pen, IntPtr path);

    [DllImport("gdiplus.dll")]
    public static extern int GdipFillEllipse(IntPtr graphics, IntPtr brush, float x, float y, float width, float height);

    [DllImport("gdiplus.dll")]
    public static extern int GdipDrawEllipse(IntPtr graphics, IntPtr pen, float x, float y, float width, float height);

    [DllImport("gdiplus.dll")]
    public static extern int GdipDrawArc(IntPtr graphics, IntPtr pen, float x, float y, float width, float height, float startAngle, float sweepAngle);

    [DllImport("gdiplus.dll")]
    public static extern int GdipDrawLine(IntPtr graphics, IntPtr pen, float x1, float y1, float x2, float y2);

    [DllImport("gdiplus.dll")]
    public static extern int GdipFillPolygon(IntPtr graphics, IntPtr brush, IntPtr points, int count, int fillMode);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    public static extern int GdipCreateFontFamilyFromName(string name, IntPtr fontCollection, out IntPtr fontFamily);

    [DllImport("gdiplus.dll")]
    public static extern int GdipGetGenericFontFamilySansSerif(out IntPtr fontFamily);

    [DllImport("gdiplus.dll")]
    public static extern int GdipCreateFont(IntPtr fontFamily, float emSize, int style, int unit, out IntPtr font);

    [DllImport("gdiplus.dll")]
    public static extern int GdipCreateStringFormat(int formatAttributes, ushort language, out IntPtr format);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetStringFormatAlign(IntPtr format, int align);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetStringFormatLineAlign(IntPtr format, int align);

    [DllImport("gdiplus.dll")]
    public static extern int GdipSetStringFormatTrimming(IntPtr format, int trimming);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    public static extern int GdipDrawString(IntPtr graphics, string str, int length, IntPtr font, ref RectFStruct layoutRect, IntPtr stringFormat, IntPtr brush);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    public static extern int GdipMeasureString(IntPtr graphics, string str, int length, IntPtr font, ref RectFStruct layoutRect, IntPtr stringFormat, out RectFStruct boundingBox, out int codepointsFitted, out int linesFilled);

    [DllImport("gdiplus.dll")]
    public static extern int GdipCreateBitmapFromStream(IntPtr stream, out IntPtr bitmap);

    [DllImport("gdiplus.dll")]
    public static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, IntPtr scan0, out IntPtr bitmap);

    [DllImport("gdiplus.dll")]
    public static extern int GdipGetImageGraphicsContext(IntPtr image, out IntPtr graphics);

    [DllImport("gdiplus.dll")]
    public static extern int GdipGetImageWidth(IntPtr image, out uint width);

    [DllImport("gdiplus.dll")]
    public static extern int GdipGetImageHeight(IntPtr image, out uint height);

    [DllImport("gdiplus.dll")]
    public static extern int GdipDrawImageRect(IntPtr graphics, IntPtr image, float x, float y, float width, float height);

    [DllImport("gdiplus.dll")]
    public static extern int GdipBitmapLockBits(IntPtr bitmap, ref RectIntStruct rect, uint flags, int format, ref BitmapDataStruct lockedBitmapData);

    [DllImport("gdiplus.dll")]
    public static extern int GdipBitmapUnlockBits(IntPtr bitmap, ref BitmapDataStruct lockedBitmapData);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    public static extern int GdipSaveImageToFile(IntPtr image, string filename, ref Guid clsidEncoder, IntPtr encoderParams);

    [DllImport("gdiplus.dll")]
    public static extern int GdipDisposeImage(IntPtr image);

    [DllImport("shlwapi.dll")]
    private static extern IntPtr SHCreateMemStream(byte[] pInit, uint cbInit);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    public static extern int SaveDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RestoreDC(IntPtr hdc, int nSavedDC);

    [DllImport("gdi32.dll")]
    public static extern int IntersectClipRect(IntPtr hdc, int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    public static extern int SetBkMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    public static extern uint SetTextColor(IntPtr hdc, uint color);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateFontW(
        int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
        uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet,
        uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);

    [DllImport("gdiplus.dll")]
    public static extern int GdipGetDC(IntPtr graphics, out IntPtr hdc);

    [DllImport("gdiplus.dll")]
    public static extern int GdipReleaseDC(IntPtr graphics, IntPtr hdc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int DrawTextW(IntPtr hdc, string lpchText, int cchText, ref RectIntStruct lprc, uint format);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, IntPtr lpBits);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UpdateLayeredWindow(
        IntPtr hwnd, IntPtr hdcDst, ref PointStruct pptDst, ref SizeStruct psize,
        IntPtr hdcSrc, ref PointStruct pptSrc, uint crKey, ref BlendFunction pblend, uint dwFlags);
}
