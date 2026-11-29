package main

import (
	"context"
	"fmt"
	"log"
	"os"
	"os/exec"
	"path/filepath"
	"sync/atomic"
	"time"
)

const phoneInterval = 20 * time.Second

// phoneMonitor tracks the Android phone's identity, battery and cameras.
type phoneMonitor struct {
	env    environment
	active func() bool          // whether an Android source is selected
	onHot  func(info phoneInfo) // called each time the phone becomes hot

	info    atomic.Pointer[phoneInfo]
	cameras atomic.Pointer[cameraList]
	listing atomic.Bool
	wake    chan struct{}
}

func newPhoneMonitor(env environment, active func() bool, onHot func(phoneInfo)) *phoneMonitor {
	return &phoneMonitor{env: env, active: active, onHot: onHot, wake: make(chan struct{}, 1)}
}

// run polls the phone every phoneInterval, or sooner after refresh.
func (m *phoneMonitor) run() (stop func()) {
	quit := make(chan struct{})
	done := make(chan struct{})
	go func() {
		defer close(done)
		wasHot := false
		for {
			info := m.poll()
			m.info.Store(info)
			hot := info != nil && info.hot()
			if hot && !wasHot && m.onHot != nil {
				m.onHot(*info)
			}
			wasHot = hot
			select {
			case <-quit:
				return
			case <-m.wake:
			case <-time.After(phoneInterval):
			}
		}
	}()
	return func() { close(quit); <-done }
}

func (m *phoneMonitor) poll() *phoneInfo {
	if !m.active() {
		return nil
	}
	ctx, cancel := context.WithTimeout(context.Background(), 8*time.Second)
	defer cancel()
	out, err := m.env.runADB(ctx, "shell", phoneInfoScript)
	if err != nil {
		return nil
	}
	if info, ok := parsePhoneInfo(out); ok {
		return &info
	}
	return nil
}

// refresh asks for an immediate poll.
func (m *phoneMonitor) refresh() {
	select {
	case m.wake <- struct{}{}:
	default:
	}
}

// listCameras reads the phone's cameras in the background; one listing at a time.
func (m *phoneMonitor) listCameras() {
	if !m.listing.CompareAndSwap(false, true) {
		return
	}
	loading := cameraList{Loading: true}
	if prev := m.cameras.Load(); prev != nil {
		loading.Cameras = prev.Cameras
	}
	m.cameras.Store(&loading)
	go func() {
		defer m.listing.Store(false)
		out, err := scrcpyList(m.env, "--list-camera-sizes")
		result := cameraList{Cameras: parseCameraList(out)}
		switch {
		case err != nil && len(result.Cameras) == 0:
			result.Error = err.Error()
		case len(result.Cameras) == 0:
			result.Error = msgNoCameras
		}
		if result.Error != "" {
			log.Printf("cameras: %s", result.Error)
		}
		m.cameras.Store(&result)
	}()
}

// scrcpyList runs scrcpy with a listing option and returns its output.
func scrcpyList(env environment, option string) (string, error) {
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	cmd := hidden(exec.CommandContext(ctx, filepath.Join(env.runtime, "scrcpy.exe"), "-d", option))
	cmd.Env = append(os.Environ(), "ADB="+env.adb)
	out, err := cmd.CombinedOutput()
	text := string(out)
	if err != nil {
		if line := lastLine(text); line != "" {
			return text, fmt.Errorf("%s: %s", msgCheckFailed, line)
		}
		return text, fmt.Errorf("%s: %v", msgCheckFailed, err)
	}
	return text, nil
}
