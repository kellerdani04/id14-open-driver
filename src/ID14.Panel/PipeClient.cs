using System.IO;
using System.IO.Pipes;
using System.Text;
using ID14.Core;

namespace ID14.Panel;

/// <summary>Connection to the iD14 service. Reconnects forever; coalesces outgoing state.</summary>
sealed class PipeClient : IDisposable
{
    readonly CancellationTokenSource _cts = new();
    StreamWriter? _writer;
    MixerState? _pending;
    readonly object _lock = new();

    public event Action<PipeMessage>? StateReceived;
    public event Action<int[]>? MetersReceived;
    public event Action<bool>? ServiceConnection;

    /// <summary>Call after subscribing to the events, or the first state can be missed.</summary>
    public void Start()
    {
        Task.Run(ReadLoop);
        Task.Run(SendLoop);
    }

    public void Send(MixerState s) { lock (_lock) _pending = s; }
    public void Reset() => Write(new PipeMessage { Op = "reset" });

    void Write(PipeMessage m)
    {
        try { lock (_lock) _writer?.WriteLine(m.Serialize()); } catch { }
    }

    async Task SendLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            MixerState? s;
            lock (_lock) { s = _pending; _pending = null; }
            if (s != null) Write(new PipeMessage { Op = "set", State = s });
            await Task.Delay(25);
        }
    }

    async Task ReadLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", PipeMessage.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(1500, _cts.Token);
                lock (_lock) _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                ServiceConnection?.Invoke(true);
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                while (pipe.IsConnected)
                {
                    var line = await reader.ReadLineAsync(_cts.Token);
                    if (line == null) break;
                    var m = PipeMessage.Parse(line);
                    if (m?.Op == "state") StateReceived?.Invoke(m);
                    else if (m?.Op == "meters" && m.Meters != null) MetersReceived?.Invoke(m.Meters);
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (Exception e) { Log(e); }
            lock (_lock) _writer = null;
            ServiceConnection?.Invoke(false);
            try { await Task.Delay(1000, _cts.Token); } catch { break; }
        }
    }

    string? _lastError;
    void Log(Exception e)
    {
        // one line per distinct failure, so a stuck connection can be diagnosed without flooding the file
        var msg = $"{e.GetType().Name}: {e.Message}";
        if (msg == _lastError) return;
        _lastError = msg;
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "iD14-panel.log"), $"{DateTime.Now:s} {msg}{Environment.NewLine}"); } catch { }
    }

    public void Dispose() => _cts.Cancel();
}
