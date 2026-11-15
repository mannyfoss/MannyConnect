// Rendering and input handling adapted from MarcusW.VncClient.Avalonia
// (https://github.com/MarcusWichelmann/MarcusW.VncClient), MIT License, Copyright (c) 2020 Marcus Wichelmann.
using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using MarcusW.VncClient;
using MarcusW.VncClient.Protocol.Implementation.MessageTypes.Outgoing;
using MarcusW.VncClient.Rendering;
using VncSize = MarcusW.VncClient.Size;
using VncPixelFormat = MarcusW.VncClient.PixelFormat;

namespace MannyConnect.App.Sessions;

/// <summary>Displays a VNC framebuffer and forwards keyboard and mouse input to the server.</summary>
public sealed class VncView : Control, MarcusW.VncClient.Rendering.IRenderTarget, IDisposable
{
    private readonly object _bitmapLock = new();
    private volatile WriteableBitmap? _bitmap;
    private readonly HashSet<KeySymbol> _pressedKeys = new();
    private bool _disposed;

    public VncView()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Arrow);
    }

    public RfbConnection? Connection { get; set; }
    public bool ViewOnly { get; set; }

    /// <summary>Raised (on the UI thread) the first time a frame arrives or the remote size changes.</summary>
    public event Action<PixelSize>? FramebufferSizeChanged;

    // ----------------------------------------------------------------- IRenderTarget

    public IFramebufferReference GrabFramebufferReference(VncSize size, IImmutableSet<MarcusW.VncClient.Screen> layout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // A (malicious) server could announce a huge desktop to exhaust memory; real desktops are far smaller.
        if (size.Width <= 0 || size.Height <= 0 || size.Width > 16384 || size.Height > 16384 || (long)size.Width * size.Height > 120_000_000)
            throw new InvalidOperationException($"The VNC server reported an unsupported screen size ({size.Width}×{size.Height}).");
        var pixelSize = new PixelSize(size.Width, size.Height);
        var sizeChanged = _bitmap is null || _bitmap.PixelSize != pixelSize;
        WriteableBitmap bitmap;
        if (sizeChanged)
        {
            bitmap = new WriteableBitmap(pixelSize, new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, AlphaFormat.Opaque);
            lock (_bitmapLock)
            {
                _bitmap?.Dispose();
                _bitmap = bitmap;
            }
        }
        else
        {
            bitmap = _bitmap!;
        }

        var locked = bitmap.Lock();
        return new FramebufferReference(locked, () => Dispatcher.UIThread.Post(() =>
        {
            if (sizeChanged)
            {
                InvalidateMeasure();
                FramebufferSizeChanged?.Invoke(pixelSize);
            }
            InvalidateVisual();
        }));
    }

    private sealed class FramebufferReference : IFramebufferReference
    {
        private ILockedFramebuffer? _locked;
        private readonly Action _done;

        public FramebufferReference(ILockedFramebuffer locked, Action done)
        {
            _locked = locked;
            _done = done;
        }

        private ILockedFramebuffer L => _locked ?? throw new ObjectDisposedException(nameof(FramebufferReference));
        public IntPtr Address => L.Address;
        public VncSize Size => new(L.Size.Width, L.Size.Height);

        // Bgra8888 in memory = 0xAARRGGBB little-endian.
        public VncPixelFormat Format => new("BGRA32", 32, 32, false, true, false, 0xFF, 0xFF, 0xFF, 0, 16, 8, 0, 0);
        public double HorizontalDpi => L.Dpi.X;
        public double VerticalDpi => L.Dpi.Y;

        public void Dispose()
        {
            var l = _locked;
            _locked = null;
            if (l is null) return;
            l.Dispose();
            _done();
        }
    }

    // ----------------------------------------------------------------- layout & render

    public PixelSize? FramebufferSize => _bitmap?.PixelSize;

    protected override Avalonia.Size MeasureOverride(Avalonia.Size availableSize)
    {
        var b = _bitmap;
        return b is null ? new Avalonia.Size(0, 0) : new Avalonia.Size(b.PixelSize.Width, b.PixelSize.Height);
    }

    public override void Render(DrawingContext context)
    {
        lock (_bitmapLock)
        {
            if (_bitmap is null) return;
            var rect = new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height);
            context.DrawImage(_bitmap, rect);
        }
    }

    // ----------------------------------------------------------------- mouse

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (SendPointer(e.GetCurrentPoint(this), Vector.Zero)) e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (SendPointer(e.GetCurrentPoint(this), Vector.Zero)) e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (SendPointer(e.GetCurrentPoint(this), Vector.Zero)) e.Handled = true;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (SendPointer(e.GetCurrentPoint(this), e.Delta)) e.Handled = true;
    }

    private bool SendPointer(PointerPoint point, Vector wheel)
    {
        var c = Connection;
        if (c is null || ViewOnly) return false;
        var pos = new Position((int)Math.Max(0, point.Position.X), (int)Math.Max(0, point.Position.Y));

        var buttons = MouseButtons.None;
        if (point.Properties.IsLeftButtonPressed) buttons |= MouseButtons.Left;
        if (point.Properties.IsMiddleButtonPressed) buttons |= MouseButtons.Middle;
        if (point.Properties.IsRightButtonPressed) buttons |= MouseButtons.Right;

        var wheelMask = MouseButtons.None;
        if (wheel.Y > 0) wheelMask |= MouseButtons.WheelUp;
        else if (wheel.Y < 0) wheelMask |= MouseButtons.WheelDown;
        if (wheel.X > 0) wheelMask |= MouseButtons.WheelRight;
        else if (wheel.X < 0) wheelMask |= MouseButtons.WheelLeft;

        if (wheelMask != MouseButtons.None) c.EnqueueMessage(new PointerEventMessage(pos, buttons | wheelMask));
        c.EnqueueMessage(new PointerEventMessage(pos, buttons));
        return true;
    }

    // ----------------------------------------------------------------- keyboard

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        var c = Connection;
        if (e.Handled || c is null || ViewOnly || string.IsNullOrEmpty(e.Text)) return;
        foreach (var ch in e.Text)
        {
            var sym = KeyMapping.GetSymbolFromChar(ch);
            if (!c.EnqueueMessage(new KeyEventMessage(true, sym))) break;
            c.EnqueueMessage(new KeyEventMessage(false, sym));
        }
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key != Key.None && SendKey(true, e.Key, e.KeyModifiers)) e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (!e.Handled && e.Key != Key.None && SendKey(false, e.Key, e.KeyModifiers)) e.Handled = true;
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        ReleaseKeys();
    }

    private bool SendKey(bool down, Key key, KeyModifiers modifiers)
    {
        var c = Connection;
        if (c is null || ViewOnly) return false;
        var includePrintable = (modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0;
        var sym = KeyMapping.GetSymbolFromKey(key, includePrintable);
        if (sym == KeySymbol.Null) return false;
        var queued = c.EnqueueMessage(new KeyEventMessage(down, sym));
        if (down && queued) _pressedKeys.Add(sym);
        else if (!down) _pressedKeys.Remove(sym);
        return queued;
    }

    private void ReleaseKeys()
    {
        var c = Connection;
        if (c is not null)
            foreach (var sym in _pressedKeys)
                if (!c.EnqueueMessage(new KeyEventMessage(false, sym))) break;
        _pressedKeys.Clear();
    }

    /// <summary>Sends Ctrl+Alt+Del.</summary>
    public void SendCtrlAltDel()
    {
        var c = Connection;
        if (c is null || ViewOnly) return;
        var keys = new[] { KeySymbol.Control_L, KeySymbol.Alt_L, KeySymbol.Delete };
        foreach (var k in keys) c.EnqueueMessage(new KeyEventMessage(true, k));
        foreach (var k in keys.Reverse()) c.EnqueueMessage(new KeyEventMessage(false, k));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_bitmapLock)
        {
            _bitmap?.Dispose();
            _bitmap = null;
        }
    }
}
