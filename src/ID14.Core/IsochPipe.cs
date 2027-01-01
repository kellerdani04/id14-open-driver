using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ID14.Core;

/// <summary>
/// One isochronous endpoint on an interface of the WinUSB-bound audio function, with a ring
/// of transfers kept in flight back to back (ContinueStream). Each transfer spans whole
/// 1 ms frames (8 microframes at high speed). Unmanaged, pinned, registered buffers.
///
/// Writes always fill every packet of their frame. There is deliberately no length to pass: a partly
/// filled frame that arrives late makes USBXHCI.SYS crash Windows (see <see cref="FullFramePacer"/>).
/// </summary>
public sealed unsafe class IsochPipe : IDisposable
{
    public const int MicroframesPerMs = 8;
    readonly IntPtr _if;               // WinUSB handle of the interface owning the pipe
    readonly byte _pipe;
    readonly bool _in;
    readonly int _slots, _packetsPerTransfer, _maxPacket, _slotBytes;
    readonly byte* _buf;
    readonly IntPtr _bufHandle;
    readonly NativeOverlapped*[] _ov;
    readonly IntPtr[] _events;
    readonly Native.USBD_ISO_PACKET_DESCRIPTOR* _desc;
    readonly bool[] _pending;          // submitted and not yet seen completed
    bool _disposed;
    int _next;      // oldest outstanding slot
    bool _started;

    public int Slots => _slots;
    public int PacketsPerTransfer => _packetsPerTransfer;
    public int MaxPacket => _maxPacket;

    /// <param name="msPerTransfer">whole milliseconds per transfer</param>
    public IsochPipe(IntPtr interfaceHandle, byte pipeId, int maxPacket, int msPerTransfer, int slots, int packetsPerMs = MicroframesPerMs)
    {
        _if = interfaceHandle; _pipe = pipeId; _in = (pipeId & 0x80) != 0;
        _slots = slots; _maxPacket = maxPacket;
        if (!_in && packetsPerMs != MicroframesPerMs) throw new ArgumentException("writes must cover all packets of a frame", nameof(packetsPerMs));
        _packetsPerTransfer = msPerTransfer * packetsPerMs;
        _slotBytes = _packetsPerTransfer * maxPacket;
        _buf = (byte*)NativeMemory.AlignedAlloc((nuint)(_slotBytes * slots), 4096);
        NativeMemory.Clear(_buf, (nuint)(_slotBytes * slots));
        if (!Native.WinUsb_RegisterIsochBuffer(_if, _pipe, (IntPtr)_buf, (uint)(_slotBytes * slots), out _bufHandle))
        {
            int err = Marshal.GetLastWin32Error();
            NativeMemory.AlignedFree(_buf);
            throw new Win32Exception(err, $"WinUsb_RegisterIsochBuffer(pipe {_pipe:X2})");
        }
        _desc = (Native.USBD_ISO_PACKET_DESCRIPTOR*)NativeMemory.AllocZeroed((nuint)(slots * _packetsPerTransfer * sizeof(Native.USBD_ISO_PACKET_DESCRIPTOR)));
        _ov = new NativeOverlapped*[slots];
        _events = new IntPtr[slots];
        _pending = new bool[slots];
        for (int i = 0; i < slots; i++)
        {
            _ov[i] = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
            _events[i] = Native.CreateEventW(IntPtr.Zero, true, false, null);
            _ov[i]->EventHandle = _events[i];
        }
    }

    public Span<byte> SlotBuffer(int slot) => new(_buf + slot * _slotBytes, _slotBytes);
    public Span<Native.USBD_ISO_PACKET_DESCRIPTOR> SlotPackets(int slot) => new(_desc + slot * _packetsPerTransfer, _packetsPerTransfer);

    /// <summary>
    /// Throws unless the endpoint is what the code was written for. A different packet size or interval
    /// would turn full frames into partly filled ones.
    /// </summary>
    public static void Require(IntPtr interfaceHandle, byte alt, byte pipeId, int maxPacket, int interval)
    {
        for (byte e = 0; Native.WinUsb_QueryPipe(interfaceHandle, alt, e, out var p); e++)
        {
            if (p.PipeId != pipeId) continue;
            if (p.PipeType == 1 /*isochronous*/ && p.MaximumPacketSize == maxPacket && p.Interval == interval) return;
            throw new NotSupportedException($"endpoint {pipeId:X2}: type {p.PipeType}, packet {p.MaximumPacketSize}, interval {p.Interval}; expected isochronous, {maxPacket}, {interval}");
        }
        throw new NotSupportedException($"endpoint {pipeId:X2} not found in alternate setting {alt}");
    }

    /// <summary>IN only: queues a full read behind the transfers already in flight.</summary>
    public void Submit(int slot)
    {
        if (!_in) throw new InvalidOperationException("writes go to an explicit frame: use SubmitAtFrame");
        Native.ResetEvent(_events[slot]);
        bool ok = Native.WinUsb_ReadIsochPipeAsap(_bufHandle, (uint)(slot * _slotBytes), (uint)_slotBytes, _started,
            (uint)_packetsPerTransfer, _desc + slot * _packetsPerTransfer, _ov[slot]);
        int err = ok ? 0 : Marshal.GetLastWin32Error();
        _started = true;
        Submitted(slot, err);
    }

    /// <summary>OUT only: sends the whole slot, every packet full, starting in the given 1 ms frame.</summary>
    public void SubmitAtFrame(int slot, uint frame)
    {
        if (_in) throw new InvalidOperationException("SubmitAtFrame is for writes");
        Native.ResetEvent(_events[slot]);
        bool ok = Native.WinUsb_WriteIsochPipe(_bufHandle, (uint)(slot * _slotBytes), (uint)_slotBytes, ref frame, _ov[slot]);
        Submitted(slot, ok ? 0 : Marshal.GetLastWin32Error());
    }

    void Submitted(int slot, int err)
    {
        _pending[slot] = err is 0 or 997 /*ERROR_IO_PENDING*/;
        if (!_pending[slot]) throw new UsbTransferException(err, 0, 0, _pipe, 0);
    }

    public uint CurrentFrame()
    {
        if (!Native.WinUsb_GetCurrentFrameNumber(_if, out uint f, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return f;
    }

    /// <summary>Waits for the oldest outstanding slot. Returns its index; throws if it failed.</summary>
    public int WaitOldest(int timeoutMs, out int bytes)
    {
        int slot = _next;
        if (Native.WaitForSingleObject(_events[slot], (uint)timeoutMs) != 0)
            throw new TimeoutException($"isoch pipe {_pipe:X2} transfer did not complete");
        _pending[slot] = false;
        if (!Native.WinUsb_GetOverlappedResult(_if, _ov[slot], out uint n, false))
        {
            int err = Marshal.GetLastWin32Error();
            _started = false; // stream broken: next submit restarts ASAP scheduling
            _next = (_next + 1) % _slots;
            throw new UsbTransferException(err, 0, 0, _pipe, 0);
        }
        bytes = (int)n;
        _next = (_next + 1) % _slots;
        return slot;
    }

    /// <summary>Like <see cref="WaitOldest"/>, but reports a failed transfer instead of throwing. -1 on timeout.</summary>
    public int TryWaitOldest(int timeoutMs, out int bytes, out int error)
    {
        int slot = _next;
        bytes = 0; error = 0;
        if (Native.WaitForSingleObject(_events[slot], (uint)timeoutMs) != 0) return -1;
        _pending[slot] = false;
        if (!Native.WinUsb_GetOverlappedResult(_if, _ov[slot], out uint n, false)) error = Marshal.GetLastWin32Error();
        bytes = (int)n;
        _next = (_next + 1) % _slots;
        return slot;
    }

    /// <summary>The next ASAP submit starts a new stream instead of continuing the broken one.</summary>
    public void RestartStream() => _started = false;

    /// <summary>Cancels what is in flight. False when a transfer still has not come back.</summary>
    public bool Abort()
    {
        Native.WinUsb_AbortPipe(_if, _pipe);
        _started = false;
        bool all = true;
        // one deadline for all slots: the owner waits only 3 s for its thread before it frees the handles
        long deadline = Environment.TickCount64 + 500;
        for (int i = 0; i < _slots; i++)
        {
            if (!_pending[i]) continue;
            if (Native.WaitForSingleObject(_events[i], (uint)Math.Max(0, deadline - Environment.TickCount64)) == 0) _pending[i] = false;
            else all = false;
        }
        _next = 0;
        return all;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Windows still owns the memory of a transfer that did not come back: leak it rather than let
        // the completion write into something else
        if (!Abort()) return;
        Native.WinUsb_UnregisterIsochBuffer(_bufHandle);
        for (int i = 0; i < _slots; i++) { Native.CloseHandle(_events[i]); NativeMemory.Free(_ov[i]); }
        NativeMemory.Free(_desc);
        NativeMemory.AlignedFree(_buf);
    }
}
