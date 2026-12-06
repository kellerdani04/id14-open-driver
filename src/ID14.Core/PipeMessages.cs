using System.Text.Json;
using System.Text.Json.Serialization;

namespace ID14.Core;

/// <summary>
/// One JSON object per line over the named pipe between the service and the control panel.
///   panel -> service: {"op":"get"} | {"op":"set","state":{...}} | {"op":"reset"}
///   service -> panel: {"op":"state","state":{...},"connected":true,"status":"...","caps":[...],"info":{...}}
///                     | {"op":"meters","meters":[...]}
/// </summary>
public sealed class PipeMessage
{
    public const string PipeName = "id14-open-driver";

    public string Op { get; set; } = "";
    public MixerState? State { get; set; }
    public bool Connected { get; set; }
    public string? Status { get; set; }
    public int[]? Meters { get; set; }
    /// <summary>Features the connected card supports (see <see cref="Cap"/>).</summary>
    public string[]? Caps { get; set; }
    public DeviceInfo? Info { get; set; }

    static readonly JsonSerializerOptions Opt = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };
    public string Serialize() => JsonSerializer.Serialize(this, Opt);
    public static PipeMessage? Parse(string line)
    {
        try { return JsonSerializer.Deserialize<PipeMessage>(line, Opt); } catch { return null; }
    }
}

public sealed class DeviceInfo
{
    public string? Product { get; set; }
    public string? Firmware { get; set; }
    /// <summary>Sample rate the card currently runs at.</summary>
    public int? SampleRate { get; set; }
    /// <summary>Whether the selected clock source is valid (locked); null if unknown.</summary>
    public bool? ClockValid { get; set; }
}
