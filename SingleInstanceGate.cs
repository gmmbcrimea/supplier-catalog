using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace SupplierCatalog;

internal sealed class SingleInstanceGate(Mutex mutex) : IDisposable
{
    private const string MutexName = @"Global\SupplierCatalog.SingleInstance";
    private const string PipeName = "SupplierCatalog.Activate";
    private readonly CancellationTokenSource stop = new();

    public static SingleInstanceGate? TryAcquire()
    {
        Mutex mutex;
        bool created;
        try { mutex = new Mutex(true, MutexName, out created); }
        catch (UnauthorizedAccessException) { return null; }
        if (created) return new(mutex);
        try { if (mutex.WaitOne(0)) return new(mutex); }
        catch (AbandonedMutexException) { return new(mutex); }
        mutex.Dispose();
        return null;
    }

    public void Listen(Action activate) => _ = ServeAsync(activate, stop.Token);

    private static async Task ServeAsync(Action activate, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(cancellationToken);
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    var message = new byte[sizeof(int)];
                    BinaryPrimitives.WriteInt32LittleEndian(message, Environment.ProcessId);
                    await server.WriteAsync(message, requestTimeout.Token);
                    if (await server.ReadAsync(message.AsMemory(0, 1), requestTimeout.Token) == 1) activate();
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    public static async Task RequestActivationAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(timeout.Token);
            var message = new byte[sizeof(int)];
            await client.ReadExactlyAsync(message, timeout.Token);
            var pid = BinaryPrimitives.ReadInt32LittleEndian(message);
            if (pid > 0) AllowSetForegroundWindow((uint)pid);
            await client.WriteAsync(new byte[] { 1 }, timeout.Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        stop.Dispose();
        mutex.ReleaseMutex();
        mutex.Dispose();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
