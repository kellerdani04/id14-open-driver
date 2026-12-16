using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ID14.Core;

/// <summary>
/// One isochronous endpoint on an interface of the WinUSB-bound audio function, with a ring
/// of transfers kept in flight back to back (ContinueStream). Each transfer spans whole
/// 1 ms frames (8 microframes at high speed). Unmanaged, pinned, registered buffers.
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
        _packetsPerTransfer = msPerTransfer * packetsPerMs;
        _slotBytes = _packetsPerTransfer * maxPacket;
        _buf = (byte*)NativeMemory.AlignedAlloc((nuint)(_slotBytes * slots), 4096);
        NativeMemory.Clear(_buf, (nuint)(_slotBytes * slots));
        if (!Native.WinUsb_RegisterIsochBuffer(_if, _pipe, (IntPtr)_buf, (uint)(_slotBytes * slots), out _bufHandle))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"WinUsb_RegisterIsochBuffer(pipe {_pipe:X2})");
        _desc = (Native.USBD_ISO_PACKET_DESCRIPTOR*)NativeMemory.AllocZeroed((nuint)(slots * _packetsPerTransfer * sizeof(Native.USBD_ISO_PACKET_DESCRIPTOR)));
        _ov = new NativeOverlapped*[slots];
        _events = new IntPtr[slots];
        for (int i = 0; i < slots; i++)
        {
            _ov[i] = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
            _events[i] = Native.CreateEventW(IntPtr.Zero, true, false, null);
            _ov[i]->EventHandle = _events[i];
        }
    }

    public Span<byte> SlotBuffer(int slot) => new(_buf + slot * _slotBytes, _slotBytes);
    public Span<Native.USBD_ISO_PACKET_DESCRIPTOR> SlotPackets(int slot) => new(_desc + slot * _packetsPerTransfer, _packetsPerTransfer);

    /// <summary>Submit slot with `length` bytes (OUT) or a full read (IN).</summary>
    public void Submit(int slot, int length = -1)
    {
        Native.ResetEvent(_events[slot]);
        bool ok;
        if (_in)
        {
            ok = Native.WinUsb_ReadIsochPipeAsap(_bufHandle, (uint)(slot * _slotBytes), (uint)_slotBytes, _started,
                (uint)_packetsPerTransfer, _desc + slot * _packetsPerTransfer, _ov[slot]);
        }
        else
        {
            ok = Native.WinUsb_WriteIsochPipeAsap(_bufHandle, (uint)(slot * _slotBytes), (uint)(length < 0 ? _slotBytes : length), _started, _ov[slot]);
        }
        _started = true;
        int err = ok ? 0 : Marshal.GetLastWin32Error();
        if (!ok && err != 997 /*ERROR_IO_PENDING*/)
            throw new UsbTransferException(err, 0, 0, _pipe, 0);
    }

    /// <summary>
    /// OUT only: schedules slot at an explicit 1 ms frame. WinUSB packs the data greedily into the
    /// first microframes of that frame (max packet each) and leaves the rest of the frame idle, so the
    /// bytes per frame are exactly what we pass - any number of audio frames per millisecond.
    /// </summary>
    public void SubmitAtFrame(int slot, int length, ref uint frame)
    {
        Native.ResetEvent(_events[slot]);
        bool ok = Native.WinUsb_WriteIsochPipe(_bufHandle, (uint)(slot * _slotBytes), (uint)length, ref frame, _ov[slot]);
        int err = ok ? 0 : Marshal.GetLastWin32Error();
        if (!ok && err != 997) throw new UsbTransferException(err, 0, 0, _pipe, 0);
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
        if (!Native.WinUsb_GetOverlappedResult(_if, _ov[slot], out uint n, false)) error = Marshal.GetLastWin32Error();
        bytes = (int)n;
        _next = (_next + 1) % _slots;
        return slot;
    }

    /// <summary>The next ASAP submit starts a new stream instead of continuing the broken one.</summary>
    public void RestartStream() => _started = false;

    public void Abort()
    {
        Native.WinUsb_AbortPipe(_if, _pipe);
        _started = false;
        for (int i = 0; i < _slots; i++) Native.WaitForSingleObject(_events[i], 200);
        _next = 0;
    }

    public void Dispose()
    {
        try { Abort(); } catch { }
        Native.WinUsb_UnregisterIsochBuffer(_bufHandle);
        for (int i = 0; i < _slots; i++) { Native.CloseHandle(_events[i]); NativeMemory.Free(_ov[i]); }
        NativeMemory.Free(_desc);
        NativeMemory.AlignedFree(_buf);
    }
}
