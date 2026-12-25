using System.IO.MemoryMappedFiles;

namespace VSScope.Core;

public sealed class SharedFrameBuffer : IDisposable
{
    private readonly Lock _sync = new();
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private string? _unixTempPath;
    private int _capacity;

    public string Name
    {
        get { lock (_sync) return _name; }
    }
    private string _name = string.Empty;

    public int Capacity
    {
        get { lock (_sync) return _capacity; }
    }

    public (string Name, int Capacity) GetSnapshot()
    {
        lock (_sync) return (_name, _capacity);
    }

    public void EnsureCapacity(int requiredBytes)
    {
        lock (_sync)
        {
            if (requiredBytes <= _capacity && _accessor is not null)
            {
                return;
            }

            DisposeCurrentLocked();
            var nextCap = Math.Max(requiredBytes, 1920 * 1080 * 4);
            var token = Guid.NewGuid().ToString("N");

            if (OperatingSystem.IsWindows())
            {
                _name = $"Local\\VSScope.Frame.{token}";
                _mmf = MemoryMappedFile.CreateNew(_name, nextCap, MemoryMappedFileAccess.ReadWrite);
            }
            else
            {
                var shmDir = Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath();
                _unixTempPath = Path.Combine(shmDir, $"vsscope-frame-{token}.shm");
                _name = _unixTempPath;
                FileStream? fs = null;
                try
                {
                    var options = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.ReadWrite,
                        Share = FileShare.ReadWrite,
                        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                    };
                    fs = new FileStream(_unixTempPath, options);
                    fs.SetLength(nextCap);
                    // Ownership of `fs` transfers to `_mmf` (`leaveOpen: false`); do NOT dispose `fs` here.
                    _mmf = MemoryMappedFile.CreateFromFile(fs, null, nextCap, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
                    fs = null;
                }
                catch
                {
                    fs?.Dispose();
                    DisposeCurrentLocked();
                    throw;
                }
            }

            _accessor = _mmf.CreateViewAccessor(0, nextCap, MemoryMappedFileAccess.Read);
            _capacity = nextCap;
        }
    }

    public unsafe void CopyTo(IntPtr destination, int byteCount)
    {
        if (destination == IntPtr.Zero)
        {
            throw new ArgumentNullException(nameof(destination));
        }

        lock (_sync)
        {
            if (_accessor is null || byteCount <= 0 || byteCount > _capacity)
            {
                throw new InvalidOperationException("SharedFrameBuffer is not initialized or byteCount exceeds capacity.");
            }

            byte* src = null;
            _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref src);
            try
            {
                Buffer.MemoryCopy(src + _accessor.PointerOffset, (void*)destination, byteCount, byteCount);
            }
            finally
            {
                _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
    }

    public unsafe void CopyToStrided(IntPtr destination, int width, int height, int destRowBytes)
    {
        if (destination == IntPtr.Zero)
        {
            throw new ArgumentNullException(nameof(destination));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        var srcRowBytes = checked(width * 4);
        var totalBytes = checked(srcRowBytes * height);
        if (destRowBytes < srcRowBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(destRowBytes));
        }

        lock (_sync)
        {
            if (_accessor is null || totalBytes <= 0 || totalBytes > _capacity)
            {
                throw new InvalidOperationException("SharedFrameBuffer is not initialized or frame exceeds capacity.");
            }

            byte* src = null;
            _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref src);
            try
            {
                var srcBase = src + _accessor.PointerOffset;
                if (destRowBytes == srcRowBytes)
                {
                    Buffer.MemoryCopy(srcBase, (void*)destination, totalBytes, totalBytes);
                }
                else
                {
                    var dstBase = (byte*)destination;
                    for (var y = 0; y < height; y++)
                    {
                        Buffer.MemoryCopy(srcBase + (long)y * srcRowBytes, dstBase + (long)y * destRowBytes, srcRowBytes, srcRowBytes);
                    }
                }
            }
            finally
            {
                _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
    }

    public byte[] ReadBytes(int byteCount)
    {
        lock (_sync)
        {
            if (_accessor is null || byteCount <= 0 || byteCount > _capacity)
            {
                throw new InvalidOperationException("SharedFrameBuffer is not initialized or byteCount exceeds capacity.");
            }

            var buffer = new byte[byteCount];
            _accessor.ReadArray(0, buffer, 0, byteCount);
            return buffer;
        }
    }

    private void DisposeCurrentLocked()
    {
        _accessor?.Dispose();
        _accessor = null;
        _mmf?.Dispose();
        _mmf = null;
        _capacity = 0;
        _name = string.Empty;

        if (_unixTempPath is not null)
        {
            try { File.Delete(_unixTempPath); } catch { }
            _unixTempPath = null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            DisposeCurrentLocked();
        }
    }
}
