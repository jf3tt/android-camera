package main

import (
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io/fs"
	"log"
	"net/url"
	"os"
	"path/filepath"
	"strconv"
	"strings"
)

const (
	sourceAndroid = "android"
	sourceIOSWiFi = "ios-wifi"
	sourceIOSUSB  = "ios-usb"
)

// preferences is the user-editable configuration. It is also the JSON shape
// exchanged with studio.html, so field names are part of that contract.
type preferences struct {
	Source, Endpoint                   string
	Lens, Size, FPS                    string
	CameraID                           string // a specific phone camera; "" picks one by Lens
	Rate, Zoom, Light, Contrast, Color int
	Mirror                             bool

	Reconnect   bool // retry after the stream is lost
	PauseIdle   bool // stop the phone stream while no application uses the camera
	CloseToTray bool // closing the window keeps the camera running in the tray
	Autostart   bool // start with Windows (mirrors the registry Run entry)
}

var defaults = preferences{
	Source: sourceAndroid, Lens: "back", Size: "1280x720", FPS: "30",
	Rate: 8, Zoom: 100, Light: 0, Contrast: 100, Color: 100,
	Reconnect: true, CloseToTray: true,
}

// streamPart drops the fields that do not affect a running stream, so that
// changing them does not restart it.
func (p preferences) streamPart() preferences {
	p.Reconnect, p.CloseToTray, p.Autostart = false, false, false
	return p
}

func (p preferences) valid() bool {
	switch p.Source {
	case sourceAndroid:
	case sourceIOSWiFi, sourceIOSUSB:
		if _, err := cameraURL(p.Endpoint); err != nil {
			return false
		}
	default:
		return false
	}
	if _, _, err := parseSize(p.Size); err != nil {
		return false
	}
	if !validCameraID(p.CameraID) {
		return false
	}
	return (p.Lens == "front" || p.Lens == "back") &&
		(p.FPS == "15" || p.FPS == "24" || p.FPS == "30") &&
		between(p.Rate, 2, 16) && between(p.Zoom, 100, 300) && between(p.Light, -50, 50) &&
		between(p.Contrast, 50, 150) && between(p.Color, 0, 200)
}

func between(v, lo, hi int) bool { return v >= lo && v <= hi }

func validCameraID(id string) bool {
	if len(id) > 3 {
		return false
	}
	for _, r := range id {
		if r < '0' || r > '9' {
			return false
		}
	}
	return true
}

// parseSize accepts only the output sizes the virtual camera supports.
func parseSize(s string) (w, h int, err error) {
	switch s {
	case "1280x720":
		return 1280, 720, nil
	case "1920x1080":
		return 1920, 1080, nil
	}
	return 0, 0, fmt.Errorf("unsupported size %q", s)
}

// filters builds the ffmpeg filter chain. Every source is letterboxed rather
// than stretched, so a phone that ignores the requested size or aspect ratio
// still produces an undistorted picture.
func (p preferences) filters(w, h int) string {
	var list []string
	if p.Source != sourceAndroid {
		list = append(list, "fps="+p.FPS) // the Android server already limits fps
	}
	if p.Zoom != 100 {
		list = append(list, fmt.Sprintf("crop=trunc(iw*100/%d/2)*2:trunc(ih*100/%d/2)*2", p.Zoom, p.Zoom))
	}
	if p.Mirror {
		list = append(list, "hflip")
	}
	if p.Light != 0 || p.Contrast != 100 || p.Color != 100 {
		list = append(list, fmt.Sprintf("eq=brightness=%.2f:contrast=%.2f:saturation=%.2f",
			float64(p.Light)/100, float64(p.Contrast)/100, float64(p.Color)/100))
	}
	list = append(list,
		fmt.Sprintf("scale=%d:%d:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=fast_bilinear", w, h),
		fmt.Sprintf("pad=%d:%d:(ow-iw)/2:(oh-ih)/2", w, h))
	return strings.Join(list, ",")
}

// cameraURL validates an iPhone stream address. Only network protocols are
// allowed because the address is handed to ffmpeg, which also understands
// file:, concat: and similar. A bare "host:port/path" is treated as http.
func cameraURL(s string) (*url.URL, error) {
	s = strings.TrimSpace(s)
	if s == "" {
		return nil, errBadURL
	}
	if !strings.Contains(s, "://") {
		s = "http://" + s
	}
	u, err := url.Parse(s)
	if err != nil {
		return nil, errBadURL
	}
	u.Scheme = strings.ToLower(u.Scheme)
	if u.Scheme != "http" && u.Scheme != "https" && u.Scheme != "rtsp" {
		return nil, errBadURL
	}
	if u.Hostname() == "" || u.Opaque != "" || u.Fragment != "" {
		return nil, errBadURL
	}
	if port := u.Port(); port != "" {
		if n, err := strconv.Atoi(port); err != nil || n < 1 || n > 65535 {
			return nil, errBadURL
		}
	}
	return u, nil
}

// defaultPort returns the port the stream listens on, explicit or implied by the scheme.
func defaultPort(u *url.URL) int {
	if n, err := strconv.Atoi(u.Port()); err == nil {
		return n
	}
	switch u.Scheme {
	case "https":
		return 443
	case "rtsp":
		return 554
	}
	return 80
}

// stored is the on-disk form: the endpoint without credentials, plus the
// credentials encrypted for the current Windows user (DPAPI).
type stored struct {
	preferences
	Secret string `json:",omitempty"`
}

type credentials struct {
	User     string `json:"u"`
	Password string `json:"p,omitempty"`
	HasPass  bool   `json:"h,omitempty"`
}

func loadPrefs(path string) preferences {
	b, err := os.ReadFile(path)
	if err != nil {
		if !errors.Is(err, fs.ErrNotExist) {
			log.Printf("settings: %v", err)
		}
		return defaults
	}
	s := stored{preferences: defaults}
	if err := json.Unmarshal(b, &s); err != nil || !s.valid() {
		log.Printf("settings: ignoring invalid file %s (%v)", path, err)
		return defaults
	}
	if s.Secret != "" {
		if u, err := cameraURL(s.Endpoint); err == nil {
			if user, err := openCredentials(s.Secret); err == nil {
				u.User = user
				s.Endpoint = u.String()
			} else {
				log.Printf("settings: cannot decrypt credentials: %v", err)
			}
		}
	}
	return s.preferences
}

func savePrefs(path string, p preferences) error {
	s := stored{preferences: p}
	if u, err := cameraURL(p.Endpoint); err == nil {
		if u.User != nil {
			if secret, err := sealCredentials(u.User); err == nil {
				s.Secret = secret
			} else {
				log.Printf("settings: credentials not saved: %v", err)
			}
			u.User = nil
		}
		s.Endpoint = u.String()
	}
	b, err := json.MarshalIndent(s, "", "  ")
	if err != nil {
		return err
	}
	return writeFileAtomic(path, b)
}

func sealCredentials(u *url.Userinfo) (string, error) {
	pass, has := u.Password()
	plain, err := json.Marshal(credentials{User: u.Username(), Password: pass, HasPass: has})
	if err != nil {
		return "", err
	}
	blob, err := protect(plain)
	if err != nil {
		return "", err
	}
	return base64.StdEncoding.EncodeToString(blob), nil
}

func openCredentials(secret string) (*url.Userinfo, error) {
	blob, err := base64.StdEncoding.DecodeString(secret)
	if err != nil {
		return nil, err
	}
	plain, err := unprotect(blob)
	if err != nil {
		return nil, err
	}
	var c credentials
	if err := json.Unmarshal(plain, &c); err != nil {
		return nil, err
	}
	if c.HasPass {
		return url.UserPassword(c.User, c.Password), nil
	}
	return url.User(c.User), nil
}

// writeFileAtomic replaces path so that readers never see a half-written
// file. The file is private to the user (os.CreateTemp uses mode 0600).
func writeFileAtomic(path string, data []byte) error {
	dir := filepath.Dir(path)
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return err
	}
	tmp, err := os.CreateTemp(dir, filepath.Base(path)+".*.tmp")
	if err != nil {
		return err
	}
	defer os.Remove(tmp.Name())
	_, err = tmp.Write(data)
	if err = errors.Join(err, tmp.Close()); err != nil {
		return err
	}
	return os.Rename(tmp.Name(), path)
}
