using AndroidCamera.Core;

namespace AndroidCamera.Core.Tests;

public class PhoneTests
{
    // Output of `scrcpy -d --list-camera-sizes` on a Redmi 9T NFC (trimmed).
    private const string RedmiCameras = """
        scrcpy 5.0.1 <https://github.com/Genymobile/scrcpy>
        [server] INFO: Device: [Xiaomi] Redmi M2010J19SY (Android 16)
        [server] INFO: List of cameras:
            --camera-id=0    (back, 4000x3000, fps={15, 24, 30}, zoom-range=[1, 8])
                - 3840x2160
                - 1920x1080
                - 1280x720
              High speed capture (--camera-high-speed):
                - 1280x720 (fps={120})
                - 720x480 (fps={120})
            --camera-id=1    (front, 3264x2448, fps={10, 15, 24, 30}, zoom-range=[1, 8])
                - 1920x1080
                - 1440x1080
        """;

    [Fact]
    public void ParseCameraList()
    {
        var got = PhoneParsing.ParseCameraList(RedmiCameras);
        PhoneCamera[] want =
        [
            new("0", "back", "4000x3000", [15, 24, 30], ["3840x2160", "1920x1080", "1280x720"]),
            new("1", "front", "3264x2448", [10, 15, 24, 30], ["1920x1080", "1440x1080"]),
        ];
        Assert.Equal(want, got);
        Assert.Empty(PhoneParsing.ParseCameraList("ERROR: no device"));
    }

    // Output of the info script on the same phone (trimmed).
    private const string RedmiInfo = "Redmi 9T NFC\r\nXiaomi\r\nM2010J19SY\r\n16\r\nCurrent Battery Service state:\r\n  AC powered: true\r\n  status: 2\r\n  health: 2\r\n  level: 96\r\n  scale: 100\r\n  voltage: 4426\r\n  temperature: 265\r\n  technology: Li-poly\r\n";

    [Fact]
    public void ParsePhoneInfo()
    {
        Assert.True(PhoneParsing.TryParsePhoneInfo(RedmiInfo, out var got));
        Assert.Equal(new PhoneInfo("Redmi 9T NFC", "16", 96, 26.5, true), got);

        Assert.True(PhoneParsing.TryParsePhoneInfo("\nGoogle\nPixel 7\n14\n  level: 40\n  scale: 200\n  status: 3\n  temperature: 431\n", out got));
        Assert.Equal("Google Pixel 7", got.Model); // fallback model
        Assert.Equal(20, got.Battery);              // scale
        Assert.False(got.Charging);
        Assert.True(got.IsHot);

        PhoneParsing.TryParsePhoneInfo("\nsamsung\nsamsung SM-G991B\n13\n  level: 5\n", out got);
        Assert.Equal("samsung SM-G991B", got.Model); // maker already in the model
        Assert.True(got.IsLowBattery);

        Assert.False(PhoneParsing.TryParsePhoneInfo("error: no devices/emulators found", out _));
    }
}
