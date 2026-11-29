package main

import (
	"bufio"
	"regexp"
	"strconv"
	"strings"
)

// phoneCamera is one camera as reported by `scrcpy --list-camera-sizes`.
type phoneCamera struct {
	ID     string
	Facing string   // back, front or external
	Max    string   // largest sensor size, e.g. 4000x3000
	FPS    []int    // supported frame rates
	Sizes  []string // supported output sizes (normal speed)
}

var (
	cameraLine = regexp.MustCompile(`--camera-id=(\d+)\s+\((\w+),\s*(\d+x\d+),\s*fps=[{\[]([\d,\s]*)[}\]]`)
	sizeLine   = regexp.MustCompile(`^\s+-\s+(\d+x\d+)\s*$`)
)

// parseCameraList reads scrcpy's camera listing. High-speed sizes are
// skipped: they need --camera-high-speed, which this program does not use.
func parseCameraList(out string) []phoneCamera {
	var cams []phoneCamera
	highSpeed := false
	sc := bufio.NewScanner(strings.NewReader(out))
	for sc.Scan() {
		line := sc.Text()
		if m := cameraLine.FindStringSubmatch(line); m != nil {
			cam := phoneCamera{ID: m[1], Facing: m[2], Max: m[3]}
			for _, f := range strings.Split(m[4], ",") {
				if n, err := strconv.Atoi(strings.TrimSpace(f)); err == nil {
					cam.FPS = append(cam.FPS, n)
				}
			}
			cams = append(cams, cam)
			highSpeed = false
			continue
		}
		if strings.Contains(line, "High speed") {
			highSpeed = true
			continue
		}
		if m := sizeLine.FindStringSubmatch(line); m != nil && len(cams) > 0 && !highSpeed {
			last := &cams[len(cams)-1]
			last.Sizes = append(last.Sizes, m[1])
		}
	}
	return cams
}

// phoneInfo is the phone's identity and battery state.
type phoneInfo struct {
	Model    string
	Android  string
	Battery  int     // percent
	TempC    float64 // battery temperature
	Charging bool
}

// Thresholds for the UI warnings.
const (
	phoneHotC       = 42.0
	phoneLowBattery = 15
)

func (i phoneInfo) hot() bool { return i.TempC >= phoneHotC }

// phoneInfoScript prints, one per line, the market name, manufacturer, model
// and Android version, followed by `dumpsys battery`.
const phoneInfoScript = "getprop ro.product.marketname; getprop ro.product.manufacturer; getprop ro.product.model; getprop ro.build.version.release; dumpsys battery"

func parsePhoneInfo(out string) (phoneInfo, bool) {
	lines := strings.Split(strings.ReplaceAll(out, "\r\n", "\n"), "\n")
	if len(lines) < 5 {
		return phoneInfo{}, false
	}
	market, maker, model := strings.TrimSpace(lines[0]), strings.TrimSpace(lines[1]), strings.TrimSpace(lines[2])
	info := phoneInfo{Android: strings.TrimSpace(lines[3]), Battery: -1}
	switch {
	case market != "":
		info.Model = market
	case maker != "" && !strings.HasPrefix(strings.ToLower(model), strings.ToLower(maker)):
		info.Model = maker + " " + model
	default:
		info.Model = model
	}
	scale := 100
	for _, l := range lines[4:] {
		k, v, ok := strings.Cut(strings.TrimSpace(l), ":")
		if !ok {
			continue
		}
		v = strings.TrimSpace(v)
		n, err := strconv.Atoi(v)
		switch k {
		case "level":
			if err == nil {
				info.Battery = n
			}
		case "scale":
			if err == nil && n > 0 {
				scale = n
			}
		case "temperature":
			if err == nil {
				info.TempC = float64(n) / 10
			}
		case "status":
			info.Charging = err == nil && (n == 2 || n == 5) // charging or full while plugged in
		}
	}
	if info.Battery >= 0 && scale != 100 {
		info.Battery = info.Battery * 100 / scale
	}
	return info, info.Model != "" && info.Battery >= 0
}
