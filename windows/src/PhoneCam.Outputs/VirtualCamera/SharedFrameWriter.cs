using System.Runtime.InteropServices;
using PhoneCam.Protocol;

namespace PhoneCam.Outputs.VirtualCamera;

/// <summary>
/// Strona producenta kanału klatek wirtualnej kamery (patrz <see cref="SharedFrameLayout"/>).
/// Otwiera albo tworzy (kto pierwszy, ten tworzy) sekcję pamięci i muteks w przestrzeni
/// Global\. Zwykły użytkownik zwykle nie ma SeCreateGlobalPrivilege – wtedy sekcję tworzy
/// źródło mediów w usłudze Frame Server, a tutaj <see cref="TryConnect"/> po prostu zwraca
/// false i należy spróbować ponownie (np. co sekundę).
/// Klasa nie jest bezpieczna wątkowo – wywołujący zapewnia jeden wątek naraz.
/// </summary>
public sealed unsafe class SharedFrameWriter : IDisposable
{
    private const uint PublishLockTimeoutMs = 5;

    private readonly string _prefix;
    private readonly Nv12Scaler _scaler = new();
    private KernelHandle? _mutex;
    private KernelHandle? _mapping;
    private byte* _view;

    public SharedFrameWriter(string sharedNamespace = SharedFrameLayout.DefaultNamespace)
    {
        _prefix = sharedNamespace ?? throw new ArgumentNullException(nameof(sharedNamespace));
    }

    public bool IsConnected => _view != null;

    /// <summary>Kod błędu Win32 ostatniej nieudanej próby połączenia (0 = brak błędu).</summary>
    public int LastConnectError { get; private set; }

    public long FramesWritten { get; private set; }
    public long FramesDropped { get; private set; }

    /// <summary>Czy źródło mediów jest uruchomione i odbiera próbki (heartbeat &lt; 2 s).</summary>
    public bool ConsumerActive
    {
        get
        {
            if (_view == null) return false;
            uint state = Volatile.Read(ref *(uint*)(_view + SharedFrameLayout.OffConsumerState));
            long heartbeat = Volatile.Read(ref *(long*)(_view + SharedFrameLayout.OffConsumerHeartbeatMs));
            return state == SharedFrameLayout.ConsumerStateStreaming &&
                   Environment.TickCount64 - heartbeat < SharedFrameLayout.ConsumerTimeoutMs;
        }
    }

    /// <summary>
    /// Rozmiar wybrany przez aplikację czytającą kamerę (1920x1080 albo 1280x720).
    /// Gdy konsument jeszcze go nie podał – 1920x1080.
    /// </summary>
    public (int Width, int Height) RequestedSize
    {
        get
        {
            if (_view == null) return (SharedFrameLayout.MaxWidth, SharedFrameLayout.MaxHeight);
            int w = (int)Volatile.Read(ref *(uint*)(_view + SharedFrameLayout.OffRequestedWidth));
            int h = (int)Volatile.Read(ref *(uint*)(_view + SharedFrameLayout.OffRequestedHeight));
            bool valid = w > 0 && h > 0 && (w & 1) == 0 && (h & 1) == 0 &&
                         w <= SharedFrameLayout.MaxWidth && h <= SharedFrameLayout.MaxHeight;
            return valid ? (w, h) : (SharedFrameLayout.MaxWidth, SharedFrameLayout.MaxHeight);
        }
    }

    /// <summary>Numer ostatnio opublikowanej klatki (0 = jeszcze żadnej).</summary>
    public long LastFrameNumber => _view == null ? 0 : Volatile.Read(ref *(long*)(_view + SharedFrameLayout.OffFrameNumber));

    /// <summary>Próbuje otworzyć albo utworzyć kanał. Nie rzuca wyjątków.</summary>
    public bool TryConnect()
    {
        if (_view != null) return true;

        nint descriptor = 0;
        try
        {
            if (!Win32Interop.ConvertStringSecurityDescriptorToSecurityDescriptor(
                    SharedFrameLayout.SecurityDescriptorSddl, Win32Interop.SddlRevision1, out descriptor, 0))
            {
                LastConnectError = Marshal.GetLastPInvokeError();
                return false;
            }
            var attributes = new Win32Interop.SecurityAttributes
            {
                Length = sizeof(Win32Interop.SecurityAttributes),
                SecurityDescriptor = descriptor,
                InheritHandle = 0,
            };

            string mutexName = SharedFrameLayout.MutexName(_prefix);
            var mutex = Win32Interop.CreateMutex(ref attributes, false, mutexName);
            if (mutex.IsInvalid)
            {
                mutex.Dispose();
                mutex = Win32Interop.OpenMutex(Win32Interop.Synchronize | Win32Interop.MutexModifyState, false, mutexName);
            }
            if (mutex.IsInvalid)
            {
                LastConnectError = Marshal.GetLastPInvokeError();
                mutex.Dispose();
                return false;
            }
            _mutex = mutex;

            if (!Lock(1000))
            {
                LastConnectError = 258; // WAIT_TIMEOUT
                Disconnect();
                return false;
            }

            bool connected = false;
            try
            {
                connected = OpenMappingLocked(ref attributes);
            }
            finally
            {
                // Najpierw zwalniamy muteks (własność jest per wątek), dopiero potem ew. zamykamy uchwyty.
                Unlock();
                if (!connected) Disconnect();
            }
            return connected;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LastConnectError = ex.HResult;
            Disconnect();
            return false;
        }
        finally
        {
            if (descriptor != 0) Win32Interop.LocalFree(descriptor);
        }
    }

    private bool OpenMappingLocked(ref Win32Interop.SecurityAttributes attributes)
    {
        string mappingName = SharedFrameLayout.MappingName(_prefix);
        bool created = false;
        var mapping = Win32Interop.OpenFileMapping(Win32Interop.FileMapRead | Win32Interop.FileMapWrite, false, mappingName);
        if (mapping.IsInvalid)
        {
            mapping.Dispose();
            mapping = Win32Interop.CreateFileMapping(-1, ref attributes, Win32Interop.PageReadWrite,
                (uint)(SharedFrameLayout.TotalSize >> 32), (uint)(SharedFrameLayout.TotalSize & 0xFFFFFFFF), mappingName);
            // Bez SeCreateGlobalPrivilege kończy się tu ERROR_ACCESS_DENIED – czekamy, aż utworzy ją źródło.
            created = !mapping.IsInvalid && Marshal.GetLastPInvokeError() != Win32Interop.ErrorAlreadyExists;
        }
        if (mapping.IsInvalid)
        {
            LastConnectError = Marshal.GetLastPInvokeError();
            mapping.Dispose();
            return false;
        }
        _mapping = mapping;

        nint view = Win32Interop.MapViewOfFile(mapping, Win32Interop.FileMapRead | Win32Interop.FileMapWrite, 0, 0,
            (nuint)SharedFrameLayout.TotalSize);
        if (view == 0)
        {
            LastConnectError = Marshal.GetLastPInvokeError();
            return false;
        }
        _view = (byte*)view;

        uint magic = *(uint*)(_view + SharedFrameLayout.OffMagic);
        if (created || magic == 0)
        {
            InitializeHeader();
        }
        else if (!HeaderIsCompatible())
        {
            LastConnectError = 1359; // ERROR_INTERNAL_ERROR – niezgodna wersja kanału
            return false;
        }

        *(uint*)(_view + SharedFrameLayout.OffProducerPid) = (uint)Environment.ProcessId;
        Volatile.Write(ref *(long*)(_view + SharedFrameLayout.OffProducerHeartbeatMs), Environment.TickCount64);
        LastConnectError = 0;
        return true;
    }

    /// <summary>
    /// Skaluje klatkę do rozmiaru żądanego przez konsumenta i publikuje ją. Zwraca false, gdy
    /// kanał nie jest połączony albo muteks był zajęty dłużej niż kilka ms (klatka pominięta).
    /// </summary>
    public bool WriteFrame(DecodedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (_view == null) return false;

        var (width, height) = RequestedSize;
        // Tylko producent zmienia LatestIndex, więc odczyt bez muteksu jest bezpieczny.
        uint back = 1u - (Volatile.Read(ref *(uint*)(_view + SharedFrameLayout.OffLatestIndex)) & 1u);
        byte* buffer = _view + SharedFrameLayout.HeaderSize + back * (long)SharedFrameLayout.BufferCapacity;

        // Zapis do tylnego bufora bez muteksu – konsument kopiuje tylko bufor LatestIndex.
        _scaler.Scale(frame, buffer, width, height);
        return Publish(back, width, height, frame.TimestampUs);
    }

    /// <summary>Publikuje gotowe ciasne NV12 o rozmiarze width x height (bez skalowania).</summary>
    public bool WriteRaw(ReadOnlySpan<byte> nv12, int width, int height, long sourceTimestampUs = 0)
    {
        if (_view == null) return false;
        int bytes = width * height * 3 / 2;
        if (width <= 0 || height <= 0 || width > SharedFrameLayout.MaxWidth || height > SharedFrameLayout.MaxHeight ||
            (width & 1) != 0 || (height & 1) != 0 || nv12.Length < bytes)
            throw new ArgumentException("Nieprawidłowy rozmiar klatki NV12.", nameof(nv12));

        uint back = 1u - (Volatile.Read(ref *(uint*)(_view + SharedFrameLayout.OffLatestIndex)) & 1u);
        byte* buffer = _view + SharedFrameLayout.HeaderSize + back * (long)SharedFrameLayout.BufferCapacity;
        nv12[..bytes].CopyTo(new Span<byte>(buffer, bytes));
        return Publish(back, width, height, sourceTimestampUs);
    }

    private bool Publish(uint back, int width, int height, long sourceTimestampUs)
    {
        long now = Environment.TickCount64;
        Volatile.Write(ref *(long*)(_view + SharedFrameLayout.OffProducerHeartbeatMs), now);
        if (!Lock(PublishLockTimeoutMs))
        {
            FramesDropped++;
            return false;
        }
        try
        {
            *(uint*)(_view + SharedFrameLayout.OffBufferWidth0 + 4 * back) = (uint)width;
            *(uint*)(_view + SharedFrameLayout.OffBufferHeight0 + 4 * back) = (uint)height;
            *(long*)(_view + SharedFrameLayout.OffSourceTimestampUs) = sourceTimestampUs;
            *(long*)(_view + SharedFrameLayout.OffFrameTimestampMs) = now;
            *(uint*)(_view + SharedFrameLayout.OffLatestIndex) = back;
            long frameNumber = *(long*)(_view + SharedFrameLayout.OffFrameNumber);
            Volatile.Write(ref *(long*)(_view + SharedFrameLayout.OffFrameNumber), frameNumber + 1);
        }
        finally
        {
            Unlock();
        }
        FramesWritten++;
        return true;
    }

    private void InitializeHeader()
    {
        new Span<byte>(_view, SharedFrameLayout.HeaderSize).Clear();
        *(uint*)(_view + SharedFrameLayout.OffMagic) = SharedFrameLayout.Magic;
        *(uint*)(_view + SharedFrameLayout.OffVersion) = SharedFrameLayout.Version;
        *(uint*)(_view + SharedFrameLayout.OffHeaderSize) = SharedFrameLayout.HeaderSize;
        *(uint*)(_view + SharedFrameLayout.OffBufferCapacity) = SharedFrameLayout.BufferCapacity;
        *(uint*)(_view + SharedFrameLayout.OffMaxWidth) = SharedFrameLayout.MaxWidth;
        *(uint*)(_view + SharedFrameLayout.OffMaxHeight) = SharedFrameLayout.MaxHeight;
    }

    private bool HeaderIsCompatible() =>
        *(uint*)(_view + SharedFrameLayout.OffMagic) == SharedFrameLayout.Magic &&
        *(uint*)(_view + SharedFrameLayout.OffVersion) == SharedFrameLayout.Version &&
        *(uint*)(_view + SharedFrameLayout.OffHeaderSize) == SharedFrameLayout.HeaderSize &&
        *(uint*)(_view + SharedFrameLayout.OffBufferCapacity) == SharedFrameLayout.BufferCapacity;

    private bool Lock(uint timeoutMs)
    {
        uint result = Win32Interop.WaitForSingleObject(_mutex!, timeoutMs);
        // WAIT_ABANDONED: poprzedni właściciel padł – muteks i tak jest nasz.
        return result == Win32Interop.WaitObject0 || result == Win32Interop.WaitAbandoned;
    }

    private void Unlock() => Win32Interop.ReleaseMutex(_mutex!);

    private void Disconnect()
    {
        if (_view != null)
        {
            Win32Interop.UnmapViewOfFile((nint)_view);
            _view = null;
        }
        _mapping?.Dispose();
        _mapping = null;
        _mutex?.Dispose();
        _mutex = null;
    }

    public void Dispose()
    {
        Disconnect();
        GC.SuppressFinalize(this);
    }

    ~SharedFrameWriter()
    {
        if (_view != null) Win32Interop.UnmapViewOfFile((nint)_view);
    }
}
