package main

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestDefaultsValid(t *testing.T) {
	if !defaults.valid() {
		t.Fatal("defaults must be valid")
	}
}

func TestValidRejects(t *testing.T) {
	cases := map[string]func(*preferences){
		"source":     func(p *preferences) { p.Source = "webcam" },
		"lens":       func(p *preferences) { p.Lens = "side" },
		"size":       func(p *preferences) { p.Size = "640x480" },
		"fps":        func(p *preferences) { p.FPS = "60" },
		"rate":       func(p *preferences) { p.Rate = 1 },
		"zoom":       func(p *preferences) { p.Zoom = 301 },
		"light":      func(p *preferences) { p.Light = -51 },
		"contrast":   func(p *preferences) { p.Contrast = 49 },
		"color":      func(p *preferences) { p.Color = 201 },
		"ios no url": func(p *preferences) { p.Source = sourceIOSWiFi },
		"ios file":   func(p *preferences) { p.Source = sourceIOSUSB; p.Endpoint = "file:///c:/x" },
	}
	for name, mutate := range cases {
		p := defaults
		mutate(&p)
		if p.valid() {
			t.Errorf("%s: expected invalid", name)
		}
	}
}

func TestCameraURL(t *testing.T) {
	ok := map[string]string{
		"http://10.0.0.2:8080/video":   "http://10.0.0.2:8080/video",
		"RTSP://phone.local/live":      "rtsp://phone.local/live",
		" 192.168.1.5:8080/mjpeg ":     "http://192.168.1.5:8080/mjpeg",
		"https://u:p%40ss@host/stream": "https://u:p%40ss@host/stream",
	}
	for in, want := range ok {
		u, err := cameraURL(in)
		if err != nil {
			t.Errorf("%q: %v", in, err)
			continue
		}
		if u.String() != want {
			t.Errorf("%q: got %q, want %q", in, u.String(), want)
		}
	}
	for _, in := range []string{"", "file:///etc/passwd", "concat:a|b", "http://", "http://host:0/", "http://host:99999/", "http://host/#x", "ftp://host/"} {
		if _, err := cameraURL(in); err == nil {
			t.Errorf("%q: expected error", in)
		}
	}
}

func TestDefaultPort(t *testing.T) {
	for in, want := range map[string]int{"http://h/": 80, "https://h/": 443, "rtsp://h/": 554, "http://h:8081/": 8081} {
		u, _ := cameraURL(in)
		if got := defaultPort(u); got != want {
			t.Errorf("%s: got %d want %d", in, got, want)
		}
	}
}

func TestFilters(t *testing.T) {
	got := defaults.filters(1280, 720)
	want := "scale=1280:720:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=fast_bilinear,pad=1280:720:(ow-iw)/2:(oh-ih)/2"
	if got != want {
		t.Errorf("android defaults:\n got %s\nwant %s", got, want)
	}
	p := defaults
	p.Source, p.Endpoint, p.FPS = sourceIOSWiFi, "http://h/", "24"
	p.Zoom, p.Mirror, p.Light, p.Contrast, p.Color = 150, true, 10, 120, 80
	got = p.filters(1920, 1080)
	for _, part := range []string{"fps=24", "crop=trunc(iw*100/150/2)*2:trunc(ih*100/150/2)*2", "hflip", "eq=brightness=0.10:contrast=1.20:saturation=0.80", "pad=1920:1080"} {
		if !strings.Contains(got, part) {
			t.Errorf("missing %q in %s", part, got)
		}
	}
	if !strings.HasPrefix(got, "fps=24,crop=") {
		t.Errorf("fps must come first, crop before scaling: %s", got)
	}
}

func TestPrefsRoundTripWithoutPlainCredentials(t *testing.T) {
	path := filepath.Join(t.TempDir(), "sub", "settings.json")
	p := defaults
	p.Source, p.Endpoint, p.Zoom = sourceIOSWiFi, "http://user:secret@10.0.0.2:8080/video", 140
	if err := savePrefs(path, p); err != nil {
		t.Fatal(err)
	}
	raw, _ := os.ReadFile(path)
	if strings.Contains(string(raw), "secret") || strings.Contains(string(raw), "user") {
		t.Fatalf("credentials stored in clear text: %s", raw)
	}
	got := loadPrefs(path)
	// Off Windows there is no DPAPI, so credentials are dropped rather than stored.
	want := p
	want.Endpoint = "http://10.0.0.2:8080/video"
	if got != want {
		t.Fatalf("got %+v\nwant %+v", got, want)
	}
}

func TestLoadPrefsFallsBack(t *testing.T) {
	dir := t.TempDir()
	if got := loadPrefs(filepath.Join(dir, "missing.json")); got != defaults {
		t.Error("missing file must give defaults")
	}
	bad := filepath.Join(dir, "bad.json")
	os.WriteFile(bad, []byte(`{"Zoom": 900}`), 0o600)
	if got := loadPrefs(bad); got != defaults {
		t.Error("invalid values must give defaults")
	}
	partial := filepath.Join(dir, "partial.json")
	os.WriteFile(partial, []byte(`{"Mirror": true}`), 0o600)
	if got := loadPrefs(partial); !got.Mirror || got.Size != defaults.Size {
		t.Errorf("partial file must merge over defaults: %+v", got)
	}
}

func TestCameraIDAndStreamPart(t *testing.T) {
	p := defaults
	for _, id := range []string{"", "0", "12"} {
		p.CameraID = id
		if !p.valid() {
			t.Errorf("camera id %q must be valid", id)
		}
	}
	for _, id := range []string{"a", "-1", "1234", "0;rm"} {
		p.CameraID = id
		if p.valid() {
			t.Errorf("camera id %q must be invalid", id)
		}
	}
	a, b := defaults, defaults
	b.Reconnect, b.CloseToTray, b.Autostart = !a.Reconnect, !a.CloseToTray, !a.Autostart
	if a.streamPart() != b.streamPart() {
		t.Error("app-only settings must not change the stream part")
	}
	b.PauseIdle = true
	if a.streamPart() == b.streamPart() {
		t.Error("PauseIdle changes the stream")
	}
}

func TestOldSettingsKeepNewDefaults(t *testing.T) {
	path := filepath.Join(t.TempDir(), "settings.json")
	os.WriteFile(path, []byte(`{"Source":"android","Lens":"front","Size":"1280x720","FPS":"30","Rate":8,"Zoom":100,"Light":0,"Contrast":100,"Color":100,"Mirror":false}`), 0o600)
	got := loadPrefs(path)
	if !got.Reconnect || !got.CloseToTray || got.PauseIdle || got.Lens != "front" {
		t.Fatalf("got %+v", got)
	}
}
