package main

import (
	"bytes"
	"encoding/base64"
	"image/jpeg"
	"strings"
	"testing"
)

func TestThumbnail(t *testing.T) {
	w, h := 1280, 720
	frame := make([]byte, w*h*3)
	for i := 0; i < len(frame); i += 3 {
		frame[i], frame[i+1], frame[i+2] = 10, 20, 250 // BGR: red
	}
	th := makeThumbnail(frame, w, h)
	if th.w != 640 || th.h != 360 || len(th.pix) != 640*360*3 {
		t.Fatalf("size %dx%d len %d", th.w, th.h, len(th.pix))
	}
	b64, err := th.jpegBase64()
	if err != nil {
		t.Fatal(err)
	}
	raw, _ := base64.StdEncoding.DecodeString(b64)
	img, err := jpeg.Decode(bytes.NewReader(raw))
	if err != nil {
		t.Fatal(err)
	}
	r, g, b, _ := img.At(100, 100).RGBA()
	if r>>8 < 200 || g>>8 > 60 || b>>8 > 60 {
		t.Errorf("expected red, got %d %d %d", r>>8, g>>8, b>>8)
	}
}

func TestThumbnailAveragesNoise(t *testing.T) {
	// A 1080p checkerboard of black and white pixels must become even gray,
	// not keep one of the two colours as nearest-neighbour sampling would.
	w, h := 1920, 1080
	frame := make([]byte, w*h*3)
	for y := 0; y < h; y++ {
		for x := 0; x < w; x++ {
			if (x+y)%2 == 0 {
				i := 3 * (y*w + x)
				frame[i], frame[i+1], frame[i+2] = 255, 255, 255
			}
		}
	}
	th := makeThumbnail(frame, w, h)
	if th.w != 960 || th.h != 540 {
		t.Fatalf("size %dx%d", th.w, th.h)
	}
	for i, v := range th.pix {
		if v < 120 || v > 135 {
			t.Fatalf("pixel byte %d = %d, want ~127", i, v)
		}
	}
}

func BenchmarkThumbnail1080p(b *testing.B) {
	frame := make([]byte, 1920*1080*3)
	for i := 0; i < b.N; i++ {
		makeThumbnail(frame, 1920, 1080).jpegBase64()
	}
}

func TestTail(t *testing.T) {
	// Only the last 10 bytes survive: "0123456789" is exactly the limit.
	tl := newTail(10)
	tl.Write([]byte("dropped line\n"))
	tl.Write([]byte("0123456789"))
	if got := tl.LastLine(); got != "0123456789" {
		t.Errorf("got %q", got)
	}
	tl.Write([]byte("ab"))
	if got := tl.LastLine(); got != "23456789ab" {
		t.Errorf("after overflow got %q", got)
	}
	tl = newTail(100)
	tl.Write([]byte(strings.Repeat("x", 10) + "\nlast\r\n"))
	if got := tl.LastLine(); got != "last" {
		t.Errorf("got %q", got)
	}
	if newTail(10).LastLine() != "" {
		t.Error("empty tail")
	}
}

// The fast 2×2 path must match the generic block average (up to rounding).
func TestHalveMatchesBlockAverage(t *testing.T) {
	w, h := 1280, 720
	frame := make([]byte, w*h*3)
	for i := range frame {
		frame[i] = byte(i*31 + i/7)
	}
	got := makeThumbnail(frame, w, h)
	for y := 0; y < got.h; y++ {
		for x := 0; x < got.w; x++ {
			for ch := 0; ch < 3; ch++ {
				sum := 0
				for dy := 0; dy < 2; dy++ {
					for dx := 0; dx < 2; dx++ {
						sum += int(frame[3*((2*y+dy)*w+2*x+dx)+ch])
					}
				}
				if d := int(got.pix[3*(y*got.w+x)+ch]) - sum/4; d < 0 || d > 1 {
					t.Fatalf("(%d,%d,%d): got %d want %d", x, y, ch, got.pix[3*(y*got.w+x)+ch], sum/4)
				}
			}
		}
	}
}
