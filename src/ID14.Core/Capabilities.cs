namespace ID14.Core;

/// <summary>
/// Features whose device control is not certain for every firmware. The service discovers them on
/// each connect (a light read of the control) and reports the set to the panel, which only enables
/// what the connected card really supports. Features that are always present need no entry.
/// </summary>
public static class Cap
{
    public const string SampleRate = "sampleRate";
    public const string Clock = "clock";
    public const string Boost = "boost";
    public const string TalkbackSource = "talkbackSource";
    public const string MonoMode = "monoMode";
    public const string DimLevel = "dimLevel";
    public const string Meters = "meters";
    /// <summary>Output routing matrix (needs hardware-verified router codes).</summary>
    public const string Routing = "routing";
    /// <summary>Separate headphone level and mute (control not identified yet on the MkI).</summary>
    public const string Phones = "phones";
    /// <summary>ADAT / S/PDIF optical input format (control not identified yet on the MkI).</summary>
    public const string OpticalFormat = "opticalFormat";
    /// <summary>iD button function assignment (mechanism not identified yet on the MkI).</summary>
    public const string IdButton = "idButton";
    /// <summary>Phase invert on optical inputs (some firmware refuses it).</summary>
    public const string OpticalPhase = "opticalPhase";

    /// <summary>Why a feature is unavailable, for the panel's tooltips.</summary>
    public static string WhyMissing(string cap) => cap switch
    {
        Routing => "Output routing codes for the iD14 MkI are not verified on hardware yet, so routing is left as the card has it.",
        Phones => "The headphone level control of the iD14 MkI has not been identified yet; use the encoder on the card.",
        OpticalFormat => "The optical format control of the iD14 MkI has not been identified yet.",
        IdButton => "The iD button assignment mechanism of the iD14 MkI has not been identified yet.",
        Meters => "This firmware does not report meter levels over USB.",
        _ => "The connected card's firmware does not support this control.",
    };
}
