using System.IO.MemoryMappedFiles;

namespace VSScope.Core;

public sealed class SharedFrameBuffer : IDisposable
{
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private string? _unixTempPath;
    private int _capacity;

    public string Name { get; private set; } = string.Empty;
    public int Capacity => _capacity;

    public void EnsureCapacity(int requiredBytes)
    {
        if (requiredBytes <= _capacity && _accessor is not null)
        {
            return;
        }

        DisposeCurrent();
        var nextCap = Math.Max(requiredBytes, 1920 * 1080 * 4);
        var token = Guid.NewGuid().ToString("N");

        if (OperatingSystem.IsWindows())
        {
            Name = $"Local\\VSScope.Frame.{token}";
            _mmf = MemoryMappedFile.CreateNew(Name, nextCap, MemoryMappedFileAccess.ReadWrite);
        }
        else
        {
            var shmDir = Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath();
            _unixTempPath = Path.Combine(shmDir, $"vsscope-frame-{token}.shm");
            Name = _unixTempPath;
            using var fs = new FileStream(_unixTempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            fs.SetLength(nextCap);
            _mmf = MemoryMappedFile.CreateFromFile(fs, null, nextCap, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false);
        }

        _accessor = _mmf.CreateViewAccessor(0, nextCap, MemoryMappedFileAccess.Read);
        _capacity = nextCap;
    }

    public unsafe void CopyTo(IntPtr destination, int byteCount)
    {
        if (_accessor is null || byteCount <= 0 || byteCount > _capacity)
        {
            throw new InvalidOperationException("SharedFrameBuffer is not initialized or byteCount exceeds capacity.");
        }

        byte* src = null;
        _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref src);
        try
        {
            Buffer.MemoryCopy(src, (void*)destination, byteCount, byteCount);
        }
        finally
        {
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    public byte[] ReadBytes(int byteCount)
    {
        if (_accessor is null || byteCount <= 0 || byteCount > _capacity)
        {
            throw new InvalidOperationException("SharedFrameBuffer is not initialized or byteCount exceeds capacity.");
        }

        var buffer = new byte[byteCount];
        _accessor.ReadArray(0, buffer, 0, byteCount);
        return buffer;
    }

    private void DisposeCurrent()
    {
        _accessor?.Dispose();
        _accessor = null;
        _mmf?.Dispose();
        _mmf = null;
        _capacity = 0;

        if (_unixTempPath is not null)
        {
            try { File.Delete(_unixTempPath); } catch { }
            _unixTempPath = null;
        }
    }

    public void Dispose() => DisposeCurrent();
}
