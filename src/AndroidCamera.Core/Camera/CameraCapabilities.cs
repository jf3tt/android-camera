using System.Globalization;

namespace AndroidCamera.Core;

/// <summary>
/// The camera controls the phone supports, as our scrcpy server reports them when the stream starts
/// (a log line <c>acam-caps: awb=auto,lock,daylight,… kelvin=2000-10000 af=continuous,lock,manual focus=10.00</c>).
/// </summary>
/// <param name="WhiteBalance">Values of <see cref="WhiteBalanceChoice"/> the camera supports.</param>
/// <param name="Focus">Values of <see cref="FocusChoice"/> the camera supports; empty for a fixed-focus camera.</param>
/// <param name="FocusDiopters">The closest focus distance in diopters (1 / metres); 0 when the lens cannot be set manually.</param>
/// <param name="SupportsExposureLock">Whether the server and camera support locking auto-exposure.</param>
public sealed record CameraCapabilities(IReadOnlyList<string> WhiteBalance, int MinKelvin, int MaxKelvin, IReadOnlyList<string> Focus, double FocusDiopters,
    bool SupportsExposureLock = false)
{
    public const string Marker = "acam-caps:";

    /// <summary>What every camera is assumed to support until the server has reported the real list.</summary>
    public static CameraCapabilities Unknown { get; } = new(
        [WhiteBalanceChoice.Auto, WhiteBalanceChoice.Lock, WhiteBalanceChoice.Daylight, WhiteBalanceChoice.Cloudy,
            WhiteBalanceChoice.Incandescent, WhiteBalanceChoice.Fluorescent],
        WhiteBalanceChoice.MinKelvin, WhiteBalanceChoice.MaxKelvin, [FocusChoice.Continuous, FocusChoice.Lock], 0);

    public bool Supports(string whiteBalance) => WhiteBalance.Contains(whiteBalance);

    /// <summary>Reads the server's line; null when <paramref name="line"/> is not one.</summary>
    public static CameraCapabilities? TryParse(string line)
    {
        var at = line.IndexOf(Marker, StringComparison.Ordinal);
        if (at < 0) return null;
        IReadOnlyList<string> awb = [], af = [];
        int min = WhiteBalanceChoice.MinKelvin, max = WhiteBalanceChoice.MaxKelvin;
        double focus = 0;
        bool supportsExposureLock = false;
        foreach (var token in line[(at + Marker.Length)..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq < 0) continue;
            var (key, value) = (token[..eq], token[(eq + 1)..]);
            switch (key)
            {
                case "awb":
                    awb = value.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(WhiteBalanceChoice.IsValid).ToArray();
                    break;
                case "af":
                    af = value.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(FocusChoice.IsValid).ToArray();
                    break;
                case "kelvin":
                    var dash = value.IndexOf('-');
                    if (dash > 0 && int.TryParse(value[..dash], CultureInfo.InvariantCulture, out var lo) &&
                        int.TryParse(value[(dash + 1)..], CultureInfo.InvariantCulture, out var hi) && lo < hi)
                    {
                        min = Math.Max(lo, WhiteBalanceChoice.MinKelvin);
                        max = Math.Min(hi, WhiteBalanceChoice.MaxKelvin);
                    }
                    break;
                case "focus":
                    double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out focus);
                    break;
                case "ae":
                    supportsExposureLock = value.Split(',').Contains("lock");
                    break;
            }
        }
        if (awb.Count == 0 && !supportsExposureLock) return null;
        return new CameraCapabilities(awb, min, max, af, focus, supportsExposureLock);
    }

    /// <summary>
    /// The distance a manual focus position (0 = infinity … 100 = closest) stands for, as the server maps it
    /// (diopters = closest × (position / 100)²), in metres; infinity for 0.
    /// </summary>
    public double FocusMetres(int position)
    {
        var f = position / 100.0;
        var diopters = FocusDiopters * f * f;
        return diopters <= 0 ? double.PositiveInfinity : 1 / diopters;
    }
}
