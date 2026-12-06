using System.IO;
using ID14.Core;

namespace ID14.Panel;

/// <summary>Mixer presets: one JSON file each under %AppData%\iD14 Open Driver\Presets.</summary>
static class Presets
{
    public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iD14 Open Driver", "Presets");
    public const string Extension = ".id14preset";

    public static List<(string name, DateTime time)> List()
    {
        if (!Directory.Exists(Dir)) return new();
        return Directory.GetFiles(Dir, "*" + Extension)
            .Select(f => (Path.GetFileNameWithoutExtension(f), File.GetLastWriteTime(f)))
            .OrderBy(p => p.Item1, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static string PathOf(string name) => Path.Combine(Dir, Clean(name) + Extension);

    public static string Clean(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Trim().Where(c => !bad.Contains(c)).ToArray());
        return s.Length == 0 ? "Preset" : s.Length > 40 ? s[..40] : s;
    }

    public static void Save(string path, MixerState s)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        s.Save(path);
    }

    /// <summary>Reads a preset; the caller keeps its own device-wide settings (sample rate, clock).</summary>
    public static MixerState? Load(string path)
    {
        try { return MixerState.FromJson(File.ReadAllText(path)); } catch { return null; }
    }

    public static void Delete(string name) { try { File.Delete(PathOf(name)); } catch { } }
}
