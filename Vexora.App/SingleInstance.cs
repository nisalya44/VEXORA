using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
namespace Vexora.App;

/// <summary>Hands files opened from Explorer to the VEXORA window that is already running.</summary>
internal sealed class SingleInstance : IDisposable
{
    private static readonly int Session = Process.GetCurrentProcess().SessionId;
    private static readonly string PipeName = $"Nisalya.VEXORA.open.{Environment.UserName}.{Session}";
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _stop = new();

    /// <summary>False when another VEXORA is running or starting.</summary>
    public bool IsFirst { get; }

    public SingleInstance()
    {
        _mutex = new Mutex(false, @"Local\Nisalya.VEXORA.running", out bool created);
        IsFirst = created;
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    public bool TrySend(IReadOnlyList<string> files)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(5000);                                   // the first copy may still be starting
            if (OperatingSystem.IsWindows()) AllowSetForegroundWindow(-1);   // let it come to the front
            var bytes = Encoding.UTF8.GetBytes(string.Join('\n', files));
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            return true;
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary><paramref name="received"/> is called on a background thread.</summary>
    public void Listen(Action<string[]> received)
    {
        var token = _stop.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(token);
                    using var reader = new StreamReader(pipe, Encoding.UTF8);
                    var files = (await reader.ReadToEndAsync(token)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    if (files.Length > 0) received(files);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(500); }
            }
        });
    }

    public void Dispose()
    {
        _stop.Cancel();
        _mutex.Dispose();
    }
}
