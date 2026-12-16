using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using ID14.Core;

namespace ID14.Service;

/// <summary>Named-pipe endpoint the control panel talks to (local users only).</summary>
public sealed class PipeServer(StateHub hub, ILogger<PipeServer> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                var sec = new PipeSecurity();
                sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                // the account this process runs as must be able to create further instances of its own pipe
                sec.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
                sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
                // refuse anything coming over the network
                sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
                pipe = NamedPipeServerStreamAcl.Create(PipeMessage.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, sec);
                await pipe.WaitForConnectionAsync(stop);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { log.LogWarning("pipe: {e}", e.Message); await Task.Delay(1000, stop); continue; }
            _ = Task.Run(() => Serve(pipe, stop), stop);
        }
    }

    async Task Serve(NamedPipeServerStream pipe, CancellationToken stop)
    {
        var writeLock = new SemaphoreSlim(1, 1);
        var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        async Task Send(PipeMessage m)
        {
            if (!pipe.IsConnected) return;
            await writeLock.WaitAsync();
            try { await writer.WriteLineAsync(m.Serialize()); } catch { } finally { writeLock.Release(); }
        }
        PipeMessage StateMsg() => new() { Op = "state", State = hub.Snapshot(), Connected = hub.Connected, Status = hub.Status, Caps = hub.Caps, Info = hub.Info };

        Action<object?> onChanged = origin => { if (!ReferenceEquals(origin, pipe)) _ = Send(StateMsg()); };
        long lastMeter = 0;
        Action<int[]> onMeters = m =>
        {
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref lastMeter) < 45) return;
            Interlocked.Exchange(ref lastMeter, now);
            _ = Send(new PipeMessage { Op = "meters", Meters = m });
        };
        hub.Changed += onChanged;
        hub.MetersReady += onMeters;
        try
        {
            await Send(StateMsg());
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            while (!stop.IsCancellationRequested && pipe.IsConnected)
            {
                var line = await reader.ReadLineAsync(stop);
                if (line == null) break;
                var msg = PipeMessage.Parse(line);
                switch (msg?.Op)
                {
                    case "get": await Send(StateMsg()); break;
                    case "set" when msg.State != null:
                        if (msg.State.Inputs.Count == Protocol.MixerInputs) hub.Replace(msg.State, pipe);
                        break;
                    case "reset": hub.Replace(new MixerState()); break;
                    case "raw" when msg.Raw is { } q:
                    {
                        string result;
                        try { result = await hub.Raw(q); } catch (Exception e) { result = "error: " + e.Message; }
                        log.LogInformation("raw {op} {e:X2}/{s:X2}/{c} {d} -> {r}", q.Set ? "set" : "get", q.Entity, q.Selector, q.Channel, q.Data, result);
                        await Send(new PipeMessage { Op = "raw", Status = result });
                        break;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            hub.Changed -= onChanged;
            hub.MetersReady -= onMeters;
            pipe.Dispose();
        }
    }
}
