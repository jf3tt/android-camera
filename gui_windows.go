package main

import (
	_ "embed"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"path/filepath"
	"sync/atomic"
	"time"
	"unsafe"

	webview "github.com/jchv/go-webview2"
	"golang.org/x/sys/windows"
)

//go:embed studio.html
var page string

var user32 = windows.NewLazySystemDLL("user32.dll")

const monitorInterval = 140 * time.Millisecond

// singleInstance returns release=nil when another copy already runs; that copy's window is brought to front.
func singleInstance() (release func(), err error) {
	name, _ := windows.UTF16PtrFromString(`Local\AndroidUsbCameraSettingsWindow`)
	h, err := windows.CreateMutex(nil, false, name)
	if h == 0 {
		return nil, err
	}
	if errors.Is(err, windows.ERROR_ALREADY_EXISTS) {
		windows.CloseHandle(h)
		title, _ := windows.UTF16PtrFromString(appTitle)
		if hw, _, _ := user32.NewProc("FindWindowW").Call(0, uintptr(unsafe.Pointer(title))); hw != 0 {
			user32.NewProc("ShowWindow").Call(hw, windows.SW_SHOW)
			user32.NewProc("ShowWindow").Call(hw, windows.SW_RESTORE)
			user32.NewProc("SetForegroundWindow").Call(hw)
		}
		return nil, nil
	}
	return func() { windows.CloseHandle(h) }, nil
}

// pageConfig is what the page loads once at start.
type pageConfig struct {
	Settings preferences
	Defaults preferences
}

func gui(env environment, startHidden bool) error {
	w := webview.NewWithOptions(webview.WebViewOptions{
		DataPath:  filepath.Join(env.base, "StudioView"),
		AutoFocus: true,
		WindowOptions: webview.WindowOptions{
			IconId: 1, Title: appTitle, Width: 1120, Height: 735, Center: true,
		},
	})
	if w == nil {
		return userError(msgWebView)
	}
	defer w.Destroy()

	prefs := loadPrefs(env.prefs)
	prefs.Autostart = autostartEnabled() // the registry is the source of truth

	var t *tray // set before the stream starts, read by the callbacks below
	c := newCamera(newBackend(env), defaultTiming, prefs, func(err error) {
		if t != nil && !t.visible() {
			t.notify(msgTrayLost, err.Error(), true)
		}
	})
	defer c.close()

	t, err := newTray(c, uintptr(w.Window()))
	if err != nil {
		log.Printf("tray unavailable: %v", err) // the window still works without it
		t = nil
	} else {
		defer t.remove()
		if startHidden {
			t.hide()
		}
	}

	phone := newPhoneMonitor(env,
		func() bool { return c.current().Source == sourceAndroid },
		func(info phoneInfo) {
			if t != nil {
				t.notify(info.Model, fmt.Sprintf(msgTrayHot, info.TempC), true)
			}
		})
	defer phone.run()()
	if prefs.Source == sourceAndroid {
		phone.listCameras()
	}

	c.requestStart()
	defer pushMonitor(w, c, phone, t)() // stops before w.Destroy: no Eval may reach a destroyed view

	bindings := map[string]any{
		"getConfig": func() pageConfig { return pageConfig{Settings: c.current(), Defaults: defaults} },
		// Every operation returns immediately; progress is pushed by pushMonitor.
		"operate": func(op string, p preferences) error {
			switch op {
			case "start":
				c.requestStart()
			case "stop":
				c.requestStop()
			case "apply":
				if err := c.apply(p); err != nil {
					return err
				}
				phone.refresh() // the source may have changed to Android
			case "cameras":
				phone.listCameras()
			default:
				return errUnknownOp
			}
			return nil
		},
	}
	for name, fn := range bindings {
		if err := w.Bind(name, fn); err != nil {
			return err
		}
	}
	w.SetSize(650, 500, webview.HintMin)
	w.SetHtml(page)
	w.Run()
	return nil
}

// pushMonitor sends the camera state to the page by calling
// window.onMonitor(state): on every new preview frame and at least every
// monitorInterval.
//
// A new picture is sent only after the UI thread has handled the previous
// one, so a slow window lowers the preview rate instead of building a
// backlog, and a hidden window gets no pictures at all.
//
// Pushing, rather than letting the page poll through a bound function, is
// what keeps the window live: go-webview2 resolves every bound call with a
// single PostThreadMessage, and while ffmpeg runs such a message can be lost,
// leaving the page waiting forever. Each push is itself a Dispatch, so it
// also flushes anything an earlier lost message left in the queue.
func pushMonitor(w webview.WebView, c *camera, phone *phoneMonitor, t *tray) (stop func()) {
	quit := make(chan struct{})
	done := make(chan struct{})
	go func() {
		defer close(done)
		tick := time.NewTicker(monitorInterval)
		defer tick.Stop()
		m := newMonitor()
		var inflight atomic.Bool // a picture is queued but not yet handed to the page
		for {
			periodic := false
			select {
			case <-quit:
				return
			case <-tick.C:
				periodic = true
			case <-c.frames:
			}
			visible := t == nil || t.visible()
			canPicture := visible && !inflight.Load()
			if !canPicture && !periodic {
				continue // the periodic push still runs, flushing a lost message
			}
			state, sentPicture := m.next(time.Now(), c, phone.info.Load(), phone.cameras.Load(), canPicture)
			if t != nil {
				t.setTip(state.Status)
			}
			js, err := json.Marshal(state)
			if err != nil {
				log.Printf("monitor: %v", err)
				continue
			}
			if sentPicture {
				inflight.Store(true)
			}
			w.Dispatch(func() {
				w.Eval("window.onMonitor&&window.onMonitor(" + string(js) + ")")
				if sentPicture {
					inflight.Store(false)
				}
			})
		}
	}()
	return func() {
		close(quit)
		<-done
	}
}
