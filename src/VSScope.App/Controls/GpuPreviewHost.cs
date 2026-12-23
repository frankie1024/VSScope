using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using VSScope.Core;

namespace VSScope.App.Controls;

public sealed partial class GpuPreviewHost : Control, IDisposable
{
    private ICompositionGpuInterop? _interop;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceVisual? _surfaceVisual;
    private ICompositionImportedGpuImage? _importedImage;
    private ulong _importedSurfaceId;
    private IntPtr _ownedWin32Handle;

    private WriteableBitmap? _fallbackBitmap;
    private int _frameWidth;
    private int _frameHeight;
    private bool _usingGpuSurface;

    public byte[]? CompositorLuid => _interop?.DeviceLuid;
    public bool SupportsZeroCopy { get; private set; }
    public string ActiveTransportLabel => _usingGpuSurface ? "Zero-Copy GPU" : "SHM Fallback";

    public async Task InitializeGpuInteropAsync()
    {
        if (_interop is not null) return;
        var visual = ElementComposition.GetElementVisual(this);
        if (visual is null) return;

        var compositor = visual.Compositor;
        _interop = await compositor.TryGetCompositionGpuInterop();
        if (_interop is null) return;

        if (OperatingSystem.IsWindows()
            && _interop.SupportedImageHandleTypes.Contains(KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle))
        {
            _surface = compositor.CreateDrawingSurface();
            _surfaceVisual = compositor.CreateSurfaceVisual();
            _surfaceVisual.Surface = _surface;
            ElementComposition.SetElementChildVisual(this, _surfaceVisual);
            SupportsZeroCopy = true;
            UpdateSurfaceVisualLayout(Bounds.Size);
        }
    }

    public async Task PresentExternalSurfaceAsync(SharedSurfaceInfo info)
    {
        if (_interop is null || _surface is null || _interop.IsLost)
        {
            throw new InvalidOperationException("Avalonia GPU interop is unavailable or device lost.");
        }

        _frameWidth = (int)info.Width;
        _frameHeight = (int)info.Height;

        if (_importedSurfaceId != info.SurfaceId || _importedImage is null)
        {
            await ReleaseImportedImageAsync();
            var handle = (IntPtr)info.Handle;
            var props = new PlatformGraphicsExternalImageProperties
            {
                Width = _frameWidth,
                Height = _frameHeight,
                Format = PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm,
                TopLeftOrigin = true
            };
            _importedImage = _interop.ImportImage(
                new PlatformHandle(handle, KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle),
                props);
            _importedSurfaceId = info.SurfaceId;
            _ownedWin32Handle = handle;
        }

        if (info.KeyedMutex)
        {
            await _surface.UpdateWithKeyedMutexAsync(_importedImage, 0u, 0u);
        }
        else
        {
            await _surface.UpdateAsync(_importedImage);
        }

        _usingGpuSurface = true;
        UpdateSurfaceVisualLayout(Bounds.Size);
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
            shm.CopyTo(fb.Address, width * height * 4);
        }
        InvalidateVisual();
    }

    public void ResetSurface()
    {
        ReleaseImportedImage();
        _usingGpuSurface = false;
        if (_surfaceVisual is not null)
        {
            _surfaceVisual.Size = default;
        }
        InvalidateVisual();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        UpdateSurfaceVisualLayout(arranged);
        return arranged;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_usingGpuSurface || _fallbackBitmap is null || _frameWidth <= 0 || _frameHeight <= 0)
        {
            return;
        }

        var dst = ComputeFitRect(Bounds.Size, _frameWidth, _frameHeight);
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
        {
            context.DrawImage(_fallbackBitmap, new Rect(0, 0, _frameWidth, _frameHeight), dst);
        }
    }

    private void UpdateSurfaceVisualLayout(Size bounds)
    {
        if (_surfaceVisual is null) return;
        if (!_usingGpuSurface || _frameWidth <= 0 || _frameHeight <= 0 || bounds.Width <= 0 || bounds.Height <= 0)
        {
            _surfaceVisual.Size = default;
            return;
        }

        var rect = ComputeFitRect(bounds, _frameWidth, _frameHeight);
        _surfaceVisual.Offset = new Vector3D(rect.X, rect.Y, 0);
        _surfaceVisual.Size = new Vector(rect.Width, rect.Height);
    }

    private static Rect ComputeFitRect(Size bounds, int frameW, int frameH)
    {
        var scale = Math.Min(bounds.Width / frameW, bounds.Height / frameH);
        var w = frameW * scale;
        var h = frameH * scale;
        return new Rect((bounds.Width - w) * 0.5, (bounds.Height - h) * 0.5, w, h);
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
