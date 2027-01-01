namespace ID14.Core;

/// <summary>How Mic 1 and Mic 2 reach ordinary Windows recording apps (ASIO always gets every input separately).</summary>
public enum RecordMode
{
    /// <summary>Mic 1 left, Mic 2 right.</summary>
    Stereo = 0,
    /// <summary>Both microphones on both sides, for apps that read only one channel.</summary>
    Mono = 1,
}

public static class RecordMix
{
    /// <summary>
    /// Puts the sum of the first two channels on both of them, in place. The sum is not attenuated, so a single
    /// microphone keeps its level; two loud ones together are limited to full scale. Further channels stay as
    /// they are, and a cable with fewer than two channels is left alone.
    /// </summary>
    public static void ToMono(Span<float> interleaved, int channels)
    {
        if (channels < 2) return;
        for (int i = 0; i + 1 < interleaved.Length; i += channels)
            interleaved[i] = interleaved[i + 1] = Math.Clamp(interleaved[i] + interleaved[i + 1], -1f, 1f);
    }
}
