namespace ID14.Core;

/// <summary>
/// Decides in which 1 ms USB frames playback transfers go out, when every transfer fills its frame.
///
/// WinUSB has no way to send short packets at a chosen size: it cuts the data into packets of the
/// maximum size and leaves the rest of the frame's packets out. When such a partly filled frame reaches
/// USBXHCI.SYS too late, it writes a "not accessed, late" status for the packets that are not there as
/// well, past the end of the request, and Windows stops (bug check 0x139, parameter 0xA; the overwritten
/// function pointer read 0xC0050000, USBD_STATUS_ISO_NOT_ACCESSED_LATE, in all six dumps of one PC).
///
/// So the amount of audio per transfer is fixed (all eight packets full) and the card's rate is met by
/// how far apart the transfers are: at 48 kHz 104 audio frames go out every 2 or 3 ms, 2.17 on average.
/// </summary>
public sealed class FullFramePacer
{
    /// <summary>Closer than this to the running frame counts as late.</summary>
    public const int MinLead = 3;
    /// <summary>Distance at which a late stream starts again.</summary>
    public const int RestartLead = 5;

    readonly int _framesPerTransfer;
    uint _next;
    double _fraction;
    bool _started;

    public FullFramePacer(int framesPerTransfer) { _framesPerTransfer = framesPerTransfer; }

    /// <summary>Whether a rate fits: at most one transfer per millisecond, with room for clock tolerance.</summary>
    public static bool Fits(double framesPerMs, int framesPerTransfer) => framesPerMs > 0 && framesPerMs * 1.01 <= framesPerTransfer;

    /// <summary>
    /// The USB frame for the next transfer. Every call returns a later frame than the one before, and
    /// never one closer than <see cref="MinLead"/> to <paramref name="now"/>.
    /// </summary>
    /// <param name="now">the running USB frame number, read just before submitting</param>
    /// <param name="framesPerMs">audio frames the card consumes per millisecond</param>
    /// <param name="late">the planned frame was too close or already over, so the stream skipped ahead</param>
    public uint Next(uint now, double framesPerMs, out bool late)
    {
        if (!Fits(framesPerMs / 1.01, _framesPerTransfer)) throw new ArgumentOutOfRangeException(nameof(framesPerMs));
        late = false;
        if (!_started || unchecked((int)(_next - now)) < MinLead)
        {
            late = _started;
            _started = true;
            _next = unchecked(now + RestartLead);
            _fraction = 0;
        }
        uint frame = _next;
        _fraction += _framesPerTransfer / framesPerMs;
        int whole = (int)_fraction;      // at least 1, see Fits
        _fraction -= whole;
        _next = unchecked(_next + (uint)whole);
        return frame;
    }
}
