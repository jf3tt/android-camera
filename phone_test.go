package main

import (
	"reflect"
	"testing"
)

// Output of `scrcpy -d --list-camera-sizes` on a Redmi 9T NFC (trimmed).
const redmiCameras = `scrcpy 5.0.1 <https://github.com/Genymobile/scrcpy>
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
`

func TestParseCameraList(t *testing.T) {
	got := parseCameraList(redmiCameras)
	want := []phoneCamera{
		{ID: "0", Facing: "back", Max: "4000x3000", FPS: []int{15, 24, 30}, Sizes: []string{"3840x2160", "1920x1080", "1280x720"}},
		{ID: "1", Facing: "front", Max: "3264x2448", FPS: []int{10, 15, 24, 30}, Sizes: []string{"1920x1080", "1440x1080"}},
	}
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("got  %+v\nwant %+v", got, want)
	}
	if parseCameraList("ERROR: no device") != nil {
		t.Error("no cameras expected")
	}
}

// Output of phoneInfoScript on the same phone (trimmed).
const redmiInfo = "Redmi 9T NFC\r\nXiaomi\r\nM2010J19SY\r\n16\r\nCurrent Battery Service state:\r\n  AC powered: true\r\n  status: 2\r\n  health: 2\r\n  level: 96\r\n  scale: 100\r\n  voltage: 4426\r\n  temperature: 265\r\n  technology: Li-poly\r\n"

func TestParsePhoneInfo(t *testing.T) {
	got, ok := parsePhoneInfo(redmiInfo)
	want := phoneInfo{Model: "Redmi 9T NFC", Android: "16", Battery: 96, TempC: 26.5, Charging: true}
	if !ok || got != want {
		t.Fatalf("got %+v ok=%v", got, ok)
	}
	got, ok = parsePhoneInfo("\nGoogle\nPixel 7\n14\n  level: 40\n  scale: 200\n  status: 3\n  temperature: 431\n")
	if !ok || got.Model != "Google Pixel 7" || got.Battery != 20 || got.Charging || !got.hot() {
		t.Fatalf("fallback model / scale / hot: %+v", got)
	}
	got, _ = parsePhoneInfo("\nsamsung\nsamsung SM-G991B\n13\n  level: 5\n")
	if got.Model != "samsung SM-G991B" {
		t.Errorf("maker already in model: %q", got.Model)
	}
	if _, ok := parsePhoneInfo("error: no devices/emulators found"); ok {
		t.Error("adb error must not parse")
	}
}
