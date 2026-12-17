
namespace RemoteFlash.App.Services;

// One connection to remoteflash_service.exe. The service speaks
// newline-delimited UTF-8 in both directions: ordinary host log lines and
// "@event <name> [value]" records. The reader runs on its own thread so a
// blocked ReadLine never ties up the UI or thread pool.
public sealed class ServicePipe : IDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _gate = new();
    private Thread? _readerThread;
    private bool _reading;
    private bool _disposed;

    private ServicePipe(NamedPipeClientStream pipe)
    {
        _pipe = pipe;
        _reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
        {
            NewLine = "\n",
            AutoFlush = true,
        };
    }

    public event Action<string>? LineReceived;
    public event Action<Exception?>? Closed;

    public bool Connected
    {
        get
        {
            lock (_gate)
            {
                if (_disposed)
                    return false;
                try
                {
                    return _pipe.IsConnected;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }
        }
    }

    // Connects without starting the reader so the caller can subscribe before
    // the service's snapshot (log ring, last events, service state) arrives.
    public static ServicePipe? TryConnect(int timeoutMs)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var pipe = new NamedPipeClientStream(".", ServiceProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            pipe.Connect(timeoutMs);
            return new ServicePipe(pipe);
        }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException or
                                          PlatformNotSupportedException)
        {
            pipe.Dispose();
            return null;
        }
    }

    public void StartReading()
    {
        lock (_gate)
        {
            if (_reading || _disposed)
                return;
            _reading = true;
            _readerThread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "remoteflash-service-pipe",
            };
            _readerThread.Start();
        }
    }

    public bool TryWriteLine(string line)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
        }

        _writeLock.Wait();
        try
        {
            _writer.WriteLine(line);
            return true;
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void ReadLoop()
    {
        Exception? error = null;
        try
        {
            while (true)
            {
                var line = _reader.ReadLine();
                if (line is null)
                    break;
                try
                {
                    LineReceived?.Invoke(line);
                }
                catch (Exception)
                {
                    // A UI handler must not kill the broker connection; the
                    // service still owns the host lifecycle.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or
                                              InvalidOperationException)
        {
            error = exception;
        }
        finally
        {
            Action<Exception?>? closed;
            lock (_gate)
            {
                closed = _disposed ? null : Closed;
            }
            closed?.Invoke(error);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try
        {
            _pipe.Dispose();
        }
        catch (Exception)
        {
            // The service may have already closed its end.
        }

        // The reader thread unblocks on the disposed pipe. Its stream wrappers
        // are left for the GC: disposing them here can race ReadLine.
    }
}
