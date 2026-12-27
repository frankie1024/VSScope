using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using VSScope.Core;

namespace VSScope.App.Controls;

public sealed partial class GpuPreviewHost : Control, IDisposable
{
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private ICompositionGpuInterop? _interop;
    private Task<bool>? _interopInitTask;
    private bool _interopChecked;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceVisual? _surfaceVisual;
    private ICompositionImportedGpuImage? _importedImage;
    private ulong _importedSurfaceId;
    private IntPtr _ownedWin32Handle;

    private WriteableBitmap? _fallbackBitmap;
    private int _frameWidth;
    private int _frameHeight;
    private bool _usingGpuSurface;

    private bool _fitToViewport = true;
    private double _zoomFactor = 1.0;
    private double _sarRatio = 1.0;
    private bool _useSar;
    private Vector _panOffset;
    private bool _isPanning;
    private Point _lastPointerPos;
    private string _displayScalingMode = "auto";
    private BitmapInterpolationMode? _lastAppliedInterp;
    private Rect _lastEmittedDisplayRect;
    private (uint X, uint Y)? _lastEmittedHoverPixel;
    private bool _lastEmittedHoverWasValid;
    private TopLevel? _cachedTopLevel;
    private volatile bool _supportsZeroCopy;

    public byte[]? CompositorLuid => _interop?.DeviceLuid;
    public bool SupportsZeroCopy
    {
        get => _supportsZeroCopy;
        private set => _supportsZeroCopy = value;
    }
    public bool NeedsExternalSurfaceReset => _supportsZeroCopy && Volatile.Read(ref _importedSurfaceId) == 0;
    public string ActiveTransportLabel => _usingGpuSurface
        ? L.T("零拷贝 GPU", "Zero-Copy GPU")
        : L.T("共享内存传输", "Shared Memory");
    public bool FitToViewport => _fitToViewport;
    public double ZoomFactor => _zoomFactor;
    public double EffectiveZoomFactor
    {
        get
        {
            if (!_fitToViewport || _frameWidth <= 0) return _zoomFactor;
            var rect = ComputeDisplayRect(Bounds.Size);
            if (rect.Width <= 0) return 1.0;
            return (rect.Width * GetRenderScaling()) / (_frameWidth * EffectiveSar());
        }
    }
    public Rect CurrentDisplayRect => ComputeDisplayRect(Bounds.Size);

    public bool InterceptLeftClickForTool { get; set; }
    public bool InterceptWheelForLoupe { get; set; }

    public event Action<bool, double>? ZoomChanged;
    public event Action<uint?, uint?>? PixelHovered;
    public event Action<uint, uint>? PixelClicked;
    public event Action? ToolUnlockRequested;
    public event Action<Point>? PointerPositionMoved;
    public event Action<int>? LoupeZoomWheelDelta;
    public event Action<Rect>? DisplayRectChanged;

    public GpuPreviewHost()
    {
        Focusable = true;
        ClipToBounds = true;
        PointerWheelChanged += OnPointerWheelChanged;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += (_, _) =>
        {
            if (_isPanning)
            {
                _isPanning = false;
                Cursor = Cursor.Default;
            }
        };
        PointerExited += (_, _) =>
        {
            if (_lastEmittedHoverWasValid)
            {
                _lastEmittedHoverWasValid = false;
                _lastEmittedHoverPixel = null;
                PixelHovered?.Invoke(null, null);
            }
        };
        DoubleTapped += (_, _) =>
        {
            if (InterceptLeftClickForTool) return;
            if (_fitToViewport)
            {
                SetZoom(fit: false, factor: 1.0);
            }
            else
            {
                SetZoom(fit: true, factor: 1.0);
            }
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_cachedTopLevel is not null)
        {
            _cachedTopLevel.ScalingChanged -= OnTopLevelScalingChanged;
        }
        _cachedTopLevel = TopLevel.GetTopLevel(this);
        if (_cachedTopLevel is not null)
        {
            _cachedTopLevel.ScalingChanged += OnTopLevelScalingChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_cachedTopLevel is not null)
        {
            _cachedTopLevel.ScalingChanged -= OnTopLevelScalingChanged;
            _cachedTopLevel = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTopLevelScalingChanged(object? sender, EventArgs e)
    {
        UpdateLayoutAndRedraw();
        ZoomChanged?.Invoke(_fitToViewport, _zoomFactor);
    }

    public Task<bool> InitializeGpuInteropAsync()
    {
        if (_interopChecked) return Task.FromResult(true);
        return _interopInitTask ??= InitializeGpuInteropCoreAsync();
    }

    private async Task<bool> InitializeGpuInteropCoreAsync()
    {
        try
        {
            var visual = ElementComposition.GetElementVisual(this);
            if (visual is null)
            {
                _interopInitTask = null;
                return false;
            }

            var compositor = visual.Compositor;
            var interop = await compositor.TryGetCompositionGpuInterop();
            _interopChecked = true;
            if (interop is null)
            {
                return true;
            }
            _interop = interop;

            if (OperatingSystem.IsWindows()
                && _interop.SupportedImageHandleTypes.Contains(KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle))
            {
                _surface = compositor.CreateDrawingSurface();
                _surfaceVisual = compositor.CreateSurfaceVisual();
                _surfaceVisual.Surface = _surface;
                _surfaceVisual.RenderOptions = new RenderOptions { BitmapInterpolationMode = ResolveInterpolationMode() };
                ElementComposition.SetElementChildVisual(this, _surfaceVisual);
                SupportsZeroCopy = true;
                UpdateLayoutAndRedraw();
            }
            return true;
        }
        catch
        {
            _interopInitTask = null;
            throw;
        }
    }

    public void SetZoom(bool fit, double factor)
    {
        _fitToViewport = fit;
        _zoomFactor = Math.Clamp(factor, 0.125, 32.0);
        if (fit)
        {
            _panOffset = default;
        }
        UpdateLayoutAndRedraw();
        ZoomChanged?.Invoke(_fitToViewport, _zoomFactor);
    }

    public void ZoomBy(double multiplier)
    {
        var current = EffectiveZoomFactor;
        if (current <= 0) current = 1.0;
        var next = Math.Clamp(current * multiplier, 0.125, 32.0);
        if (Math.Abs(next - 1.0) < 0.06) next = 1.0;
        SetZoom(fit: false, factor: next);
    }

    public void SetSar(bool enabled, double ratio)
    {
        var safeRatio = ratio > 0.1 ? ratio : 1.0;
        if (_useSar == enabled && Math.Abs(_sarRatio - safeRatio) < 0.0001) return;
        _useSar = enabled;
        _sarRatio = safeRatio;
        UpdateLayoutAndRedraw();
    }

    public void SetDisplayScalingMode(string? mode)
    {
        var normalized = mode is "nearest" or "bilinear" or "auto" ? mode : "auto";
        if (string.Equals(_displayScalingMode, normalized, StringComparison.Ordinal)) return;
        _displayScalingMode = normalized;
        UpdateLayoutAndRedraw();
    }

    private BitmapInterpolationMode ResolveInterpolationMode() => _displayScalingMode switch
    {
        "nearest" => BitmapInterpolationMode.None,
        "bilinear" => BitmapInterpolationMode.LowQuality,
        _ => EffectiveZoomFactor >= 0.999
            ? BitmapInterpolationMode.None
            : BitmapInterpolationMode.MediumQuality
    };

    private void ApplyInterpolationMode(BitmapInterpolationMode interp)
    {
        if (_lastAppliedInterp != interp)
        {
            _lastAppliedInterp = interp;
            RenderOptions.SetBitmapInterpolationMode(this, interp);
            if (_surfaceVisual is not null)
            {
                _surfaceVisual.RenderOptions = new RenderOptions { BitmapInterpolationMode = interp };
            }
        }
    }

    public void DisableZeroCopyFallback()
    {
        SupportsZeroCopy = false;
        _usingGpuSurface = false;
        ReleaseImportedImage();
        if (_surfaceVisual is not null)
        {
            _surfaceVisual.Size = default;
        }
    }

    public async Task PresentExternalSurfaceAsync(SharedSurfaceInfo info, bool takeHandleOwnership = true)
    {
        if (_interop is null || _surface is null || _interop.IsLost)
        {
            throw new InvalidOperationException(L.T("GPU 渲染互操作不可用或显卡设备已重置。", "GPU rendering interop is unavailable or the graphics device was lost."));
        }

        _frameWidth = (int)info.Width;
        _frameHeight = (int)info.Height;

        if (_importedSurfaceId != info.SurfaceId || _importedImage is null)
        {
            await ReleaseImportedImageAsync();
            var handle = (IntPtr)info.Handle;
            if (_interop is null || _surface is null || _interop.IsLost)
            {
                if (takeHandleOwnership && handle != IntPtr.Zero && OperatingSystem.IsWindows())
                {
                    CloseHandle(handle);
                }
                return;
            }
            var props = new PlatformGraphicsExternalImageProperties
            {
                Width = _frameWidth,
                Height = _frameHeight,
                Format = PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm,
                TopLeftOrigin = true
            };
            try
            {
                _importedImage = _interop.ImportImage(
                    new PlatformHandle(handle, KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle),
                    props);
            }
            catch
            {
                if (takeHandleOwnership && handle != IntPtr.Zero && OperatingSystem.IsWindows())
                {
                    CloseHandle(handle);
                }
                throw;
            }
            _importedSurfaceId = info.SurfaceId;
            _ownedWin32Handle = takeHandleOwnership ? handle : IntPtr.Zero;
        }

        if (_surface is null || _importedImage is null)
        {
            return;
        }

        if (info.KeyedMutex)
        {
            await _surface.UpdateWithKeyedMutexAsync(_importedImage, 0u, 0u);
        }
        else
        {
            await _surface.UpdateAsync(_importedImage);
        }

        if (_surface is null)
        {
            return;
        }

        _usingGpuSurface = true;
        UpdateLayoutAndRedraw();
    }

    public void PresentShmFrame(SharedFrameBuffer shm, int width, int height)
    {
        _usingGpuSurface = false;
        _frameWidth = width;
        _frameHeight = height;

        if (_surfaceVisual is not null)
        {
            _surfaceVisual.Size = default;
        }

        if (_fallbackBitmap is null || _fallbackBitmap.PixelSize.Width != width || _fallbackBitmap.PixelSize.Height != height)
        {
            _fallbackBitmap?.Dispose();
            _fallbackBitmap = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96),
                PixelFormat.Rgba8888,
                AlphaFormat.Opaque);
        }

        using (var fb = _fallbackBitmap.Lock())
        {
            shm.CopyToStrided(fb.Address, width, height, fb.RowBytes);
        }
        UpdateLayoutAndRedraw();
    }

    public void ResetSurface()
    {
        ReleaseImportedImage();
        _usingGpuSurface = false;
        _frameWidth = 0;
        _frameHeight = 0;
        if (_surfaceVisual is not null)
        {
            _surfaceVisual.Size = default;
        }
        InvalidateVisual();
    }

    private void UpdateLayoutAndRedraw()
    {
        ApplyInterpolationMode(ResolveInterpolationMode());
        UpdateSurfaceVisualLayout(Bounds.Size);
        if (!_usingGpuSurface)
        {
            InvalidateVisual();
        }
        var rect = ComputeDisplayRect(Bounds.Size);
        if (rect != _lastEmittedDisplayRect)
        {
            _lastEmittedDisplayRect = rect;
            DisplayRectChanged?.Invoke(rect);
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        ApplyInterpolationMode(ResolveInterpolationMode());
        UpdateSurfaceVisualLayout(arranged);
        var rect = ComputeDisplayRect(arranged);
        if (rect != _lastEmittedDisplayRect)
        {
            _lastEmittedDisplayRect = rect;
            DisplayRectChanged?.Invoke(rect);
        }
        return arranged;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // Transparent hit-test fill so pointer/wheel events work across the entire viewport.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        if (_usingGpuSurface || _fallbackBitmap is null || _frameWidth <= 0 || _frameHeight <= 0)
        {
            return;
        }

        var dst = ComputeDisplayRect(Bounds.Size);
        var interp = ResolveInterpolationMode();
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = interp }))
        {
            context.DrawImage(_fallbackBitmap, new Rect(0, 0, _frameWidth, _frameHeight), dst);
        }
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (InterceptWheelForLoupe && Math.Abs(e.Delta.Y) > 0.001)
        {
            LoupeZoomWheelDelta?.Invoke(e.Delta.Y > 0 ? 1 : -1);
            e.Handled = true;
            return;
        }
        if (_frameWidth <= 0 || _frameHeight <= 0) return;

        var pos = e.GetPosition(this);
        var before = ComputeDisplayRect(Bounds.Size);
        var scale = GetRenderScaling();
        var currentZoom = _fitToViewport
            ? (before.Width * scale) / (_frameWidth * EffectiveSar())
            : _zoomFactor;

        var factor = e.Delta.Y > 0 ? 1.25 : 0.8;
        var nextZoom = Math.Clamp(currentZoom * factor, 0.125, 32.0);
        if (Math.Abs(nextZoom - 1.0) < 0.08) nextZoom = 1.0;

        var relX = before.Width > 0 ? (pos.X - before.X) / before.Width : 0.5;
        var relY = before.Height > 0 ? (pos.Y - before.Y) / before.Height : 0.5;

        _fitToViewport = false;
        _zoomFactor = nextZoom;

        var newW = (_frameWidth * EffectiveSar() * _zoomFactor) / scale;
        var newH = (_frameHeight * _zoomFactor) / scale;
        var baseX = (Bounds.Width - newW) * 0.5;
        var baseY = (Bounds.Height - newH) * 0.5;
        _panOffset = new Vector(pos.X - relX * newW - baseX, pos.Y - relY * newH - baseY);

        UpdateLayoutAndRedraw();
        ZoomChanged?.Invoke(_fitToViewport, _zoomFactor);
        e.Handled = true;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(this).Properties;
        if (InterceptLeftClickForTool)
        {
            if (props.IsRightButtonPressed)
            {
                ToolUnlockRequested?.Invoke();
                e.Handled = true;
                return;
            }
            if (props.IsLeftButtonPressed && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                var pos = e.GetPosition(this);
                if (TryMapPointToPixel(pos, out var px, out var py))
                {
                    PixelClicked?.Invoke(px, py);
                    e.Handled = true;
                    return;
                }
            }
        }
        if (props.IsLeftButtonPressed || props.IsMiddleButtonPressed)
        {
            _isPanning = true;
            _lastPointerPos = e.GetPosition(this);
            e.Pointer.Capture(this);
            Cursor = HandCursor;
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(this);
        PointerPositionMoved?.Invoke(pos);
        if (_isPanning)
        {
            if (_fitToViewport && _frameWidth > 0)
            {
                var scale = GetRenderScaling();
                var before = ComputeDisplayRect(Bounds.Size);
                _zoomFactor = Math.Clamp((before.Width * scale) / (_frameWidth * EffectiveSar()), 0.125, 32.0);
                _fitToViewport = false;
                ZoomChanged?.Invoke(_fitToViewport, _zoomFactor);
            }
            _panOffset += new Vector(pos.X - _lastPointerPos.X, pos.Y - _lastPointerPos.Y);
            _lastPointerPos = pos;
            UpdateLayoutAndRedraw();
        }

        if (PixelHovered is null) return;
        if (TryMapPointToPixel(pos, out var px, out var py))
        {
            if (!_lastEmittedHoverWasValid || _lastEmittedHoverPixel != (px, py))
            {
                _lastEmittedHoverWasValid = true;
                _lastEmittedHoverPixel = (px, py);
                PixelHovered.Invoke(px, py);
            }
            return;
        }
        if (_lastEmittedHoverWasValid)
        {
            _lastEmittedHoverWasValid = false;
            _lastEmittedHoverPixel = null;
            PixelHovered.Invoke(null, null);
        }
    }

    private bool TryMapPointToPixel(Point pos, out uint px, out uint py)
    {
        px = 0;
        py = 0;
        if (_frameWidth <= 0 || _frameHeight <= 0) return false;
        var rect = ComputeDisplayRect(Bounds.Size);
        if (rect.Width <= 0 || rect.Height <= 0 || !rect.Contains(pos)) return false;
        px = (uint)Math.Clamp((int)Math.Floor((pos.X - rect.X) / rect.Width * _frameWidth), 0, _frameWidth - 1);
        py = (uint)Math.Clamp((int)Math.Floor((pos.Y - rect.Y) / rect.Height * _frameHeight), 0, _frameHeight - 1);
        return true;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isPanning)
        {
            _isPanning = false;
            e.Pointer.Capture(null);
            Cursor = Cursor.Default;
            e.Handled = true;
        }
    }

    private double EffectiveSar() => _useSar ? _sarRatio : 1.0;

    private double GetRenderScaling()
    {
        var tl = _cachedTopLevel ??= TopLevel.GetTopLevel(this);
        return tl?.RenderScaling is > 0 and var s ? s : 1.0;
    }

    private Rect ComputeDisplayRect(Size bounds)
    {
        if (_frameWidth <= 0 || _frameHeight <= 0 || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return default;
        }

        var scale = GetRenderScaling();
        var dispW = _frameWidth * EffectiveSar();
        double w;
        double h;

        if (_fitToViewport)
        {
            var fitScale = Math.Min(bounds.Width / dispW, bounds.Height / _frameHeight);
            w = dispW * fitScale;
            h = _frameHeight * fitScale;
        }
        else
        {
            // Exact 1:1 physical device pixel mapping: 100% zoom bypasses fractional OS DPI blur.
            w = (dispW * _zoomFactor) / scale;
            h = (_frameHeight * _zoomFactor) / scale;
        }

        var x = (bounds.Width - w) * 0.5 + (_fitToViewport ? 0 : _panOffset.X);
        var y = (bounds.Height - h) * 0.5 + (_fitToViewport ? 0 : _panOffset.Y);

        // Snap to physical pixel grid.
        x = Math.Round(x * scale) / scale;
        y = Math.Round(y * scale) / scale;
        return new Rect(x, y, w, h);
    }

    private void UpdateSurfaceVisualLayout(Size bounds)
    {
        if (_surfaceVisual is null) return;
        if (!_usingGpuSurface || _frameWidth <= 0 || _frameHeight <= 0 || bounds.Width <= 0 || bounds.Height <= 0)
        {
            _surfaceVisual.Size = default;
            return;
        }

        var rect = ComputeDisplayRect(bounds);
        _surfaceVisual.Offset = new Vector3D(rect.X, rect.Y, 0);
        _surfaceVisual.Size = new Vector(rect.Width, rect.Height);
    }

    private async Task ReleaseImportedImageAsync()
    {
        var img = _importedImage;
        var handle = _ownedWin32Handle;
        _importedImage = null;
        _importedSurfaceId = 0;
        _ownedWin32Handle = IntPtr.Zero;

        if (img is not null)
        {
            await img.DisposeAsync();
        }
        if (handle != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            CloseHandle(handle);
        }
    }

    private void ReleaseImportedImage()
    {
        var img = _importedImage;
        var handle = _ownedWin32Handle;
        _importedImage = null;
        _importedSurfaceId = 0;
        _ownedWin32Handle = IntPtr.Zero;

        if (img is not null)
        {
            _ = img.DisposeAsync().AsTask().ContinueWith(_ =>
            {
                if (handle != IntPtr.Zero && OperatingSystem.IsWindows())
                {
                    CloseHandle(handle);
                }
            }, TaskScheduler.Default);
        }
        else if (handle != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            CloseHandle(handle);
        }
    }

    public void Dispose()
    {
        ReleaseImportedImage();
        _surface?.Dispose();
        _surface = null;
        _fallbackBitmap?.Dispose();
        _fallbackBitmap = null;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
