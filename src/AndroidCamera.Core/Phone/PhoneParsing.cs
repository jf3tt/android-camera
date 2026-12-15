using System.Globalization;
using System.Text.RegularExpressions;

namespace AndroidCamera.Core;

/// <summary>One camera as reported by <c>scrcpy --list-camera-sizes</c>.</summary>
public sealed record PhoneCamera(string Id, string Facing, string Max, IReadOnlyList<int> Fps, IReadOnlyList<string> Sizes)
{
    public bool Equals(PhoneCamera? other) =>
        other is not null && Id == other.Id && Facing == other.Facing && Max == other.Max &&
        Fps.SequenceEqual(other.Fps) && Sizes.SequenceEqual(other.Sizes);

    public override int GetHashCode() => HashCode.Combine(Id, Facing, Max);
}

/// <summary>The latest result of listing the phone's cameras.</summary>
public sealed record CameraList(IReadOnlyList<PhoneCamera> Cameras, string Error = "", bool Loading = false);

/// <summary>The phone's identity and battery state.</summary>
public sealed record PhoneInfo(string Model, string Android, int Battery, double TempC, bool Charging)
{
    public const double HotCelsius = 42.0;
    public const int LowBatteryPercent = 15;

    public bool IsHot => TempC >= HotCelsius;
    public bool IsLowBattery => Battery <= LowBatteryPercent && !Charging;
}

public static partial class PhoneParsing
{
    [GeneratedRegex(@"--camera-id=(\d+)\s+\((\w+),\s*(\d+x\d+),\s*fps=[{\[]([\d,\s]*)[}\]]")]
    private static partial Regex CameraLine();

    [GeneratedRegex(@"^\s+-\s+(\d+x\d+)\s*$")]
    private static partial Regex SizeLine();

    /// <summary>
    /// Reads scrcpy's camera listing. High-speed sizes are skipped: they need
    /// --camera-high-speed, which this program does not use.
    /// </summary>
    public static IReadOnlyList<PhoneCamera> ParseCameraList(string output)
    {
        var cams = new List<(string Id, string Facing, string Max, List<int> Fps, List<string> Sizes)>();
        var highSpeed = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (CameraLine().Match(line) is { Success: true } m)
            {
                var fps = new List<int>();
                foreach (var f in m.Groups[4].Value.Split(','))
                    if (int.TryParse(f.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) fps.Add(n);
                cams.Add((m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, fps, []));
                highSpeed = false;
                continue;
            }
            if (line.Contains("High speed", StringComparison.Ordinal))
            {
                highSpeed = true;
                continue;
            }
            if (SizeLine().Match(line) is { Success: true } s && cams.Count > 0 && !highSpeed)
                cams[^1].Sizes.Add(s.Groups[1].Value);
        }
        return cams.Select(c => new PhoneCamera(c.Id, c.Facing, c.Max, c.Fps, c.Sizes)).ToList();
    }

    /// <summary>Printed one per line: market name, manufacturer, model and Android version, then <c>dumpsys battery</c>.</summary>
    public const string InfoScript =
        "getprop ro.product.marketname; getprop ro.product.manufacturer; getprop ro.product.model; getprop ro.build.version.release; dumpsys battery";

    public static bool TryParsePhoneInfo(string output, out PhoneInfo info)
    {
        info = null!;
        var lines = output.Replace("\r\n", "\n").Split('\n');
        if (lines.Length < 5) return false;
        string market = lines[0].Trim(), maker = lines[1].Trim(), model = lines[2].Trim();
        string name;
        if (market != "") name = market;
        else if (maker != "" && !model.StartsWith(maker, StringComparison.OrdinalIgnoreCase)) name = maker + " " + model;
        else name = model;

        int battery = -1, scale = 100;
        double temp = 0;
        var charging = false;
        foreach (var l in lines.Skip(4))
        {
            var t = l.Trim();
            var colon = t.IndexOf(':');
            if (colon < 0) continue;
            var key = t[..colon];
            var ok = int.TryParse(t[(colon + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n);
            switch (key)
            {
                case "level": if (ok) battery = n; break;
                case "scale": if (ok && n > 0) scale = n; break;
                case "temperature": if (ok) temp = n / 10.0; break;
                case "status": charging = ok && (n == 2 || n == 5); break; // charging or full while plugged in
            }
        }
        if (battery >= 0 && scale != 100) battery = battery * 100 / scale;
        info = new PhoneInfo(name, lines[3].Trim(), battery, temp, charging);
        return name != "" && battery >= 0;
    }
}
