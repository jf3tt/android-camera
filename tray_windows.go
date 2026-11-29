package main

import (
	"log"
	"os"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

var (
	shell32  = windows.NewLazySystemDLL("shell32.dll")
	kernel32 = windows.NewLazySystemDLL("kernel32.dll")

	procShellNotifyIcon   = shell32.NewProc("Shell_NotifyIconW")
	procRegisterClassEx   = user32.NewProc("RegisterClassExW")
	procCreateWindowEx    = user32.NewProc("CreateWindowExW")
	procDestroyWindow     = user32.NewProc("DestroyWindow")
	procDefWindowProc     = user32.NewProc("DefWindowProcW")
	procCallWindowProc    = user32.NewProc("CallWindowProcW")
	procSetWindowLongPtr  = user32.NewProc("SetWindowLongPtrW")
	procShowWindow        = user32.NewProc("ShowWindow")
	procIsWindowVisible   = user32.NewProc("IsWindowVisible")
	procSetForeground     = user32.NewProc("SetForegroundWindow")
	procPostMessage       = user32.NewProc("PostMessageW")
	procCreatePopupMenu   = user32.NewProc("CreatePopupMenu")
	procAppendMenu        = user32.NewProc("AppendMenuW")
	procTrackPopupMenu    = user32.NewProc("TrackPopupMenu")
	procDestroyMenu       = user32.NewProc("DestroyMenu")
	procGetCursorPos      = user32.NewProc("GetCursorPos")
	procLoadImage         = user32.NewProc("LoadImageW")
	procGetSystemMetrics  = user32.NewProc("GetSystemMetrics")
	procRegisterWindowMsg = user32.NewProc("RegisterWindowMessageW")
	procGetModuleHandle   = kernel32.NewProc("GetModuleHandleW")
)

const (
	wmClose       = 0x0010
	wmNull        = 0x0000
	wmCommand     = 0x0111
	wmLButtonDbl  = 0x0203
	wmRButtonUp   = 0x0205
	wmTrayCB      = 0x0400 + 77 // WM_USER range: private to our tray window
	gwlpWndProc   = ^uintptr(3) // -4
	swHide        = 0
	swShow        = 5
	swRestore     = 9
	nimAdd        = 0
	nimModify     = 1
	nimDelete     = 2
	nifMessage    = 0x1
	nifIcon       = 0x2
	nifTip        = 0x4
	nifInfo       = 0x10
	niifInfo      = 0x1
	niifWarning   = 0x2
	mfString      = 0x0
	mfChecked     = 0x8
	mfSeparator   = 0x800
	tpmReturnCmd  = 0x100
	tpmRightBtn   = 0x2
	imageIcon     = 1
	smCxSmIcon    = 49
	smCySmIcon    = 50
	lrDefaultClr  = 0
	runKey        = `Software\Microsoft\Windows\CurrentVersion\Run`
	runValue      = appTitle
	trayClassName = "AndroidUSBCameraTray"
)

// Tray menu commands.
const (
	cmdShow = iota + 1
	cmdToggle
	cmdMirror
	cmdAutostart
	cmdExit
)

// NOTIFYICONDATAW; Go inserts the same padding as the C compiler on amd64.
type notifyIconData struct {
	Size            uint32
	Wnd             uintptr
	ID              uint32
	Flags           uint32
	CallbackMessage uint32
	Icon            uintptr
	Tip             [128]uint16
	State           uint32
	StateMask       uint32
	Info            [256]uint16
	Version         uint32
	InfoTitle       [64]uint16
	InfoFlags       uint32
	GUIDItem        windows.GUID
	BalloonIcon     uintptr
}

type wndClassEx struct {
	Size       uint32
	Style      uint32
	WndProc    uintptr
	ClsExtra   int32
	WndExtra   int32
	Instance   uintptr
	Icon       uintptr
	Cursor     uintptr
	Background uintptr
	MenuName   *uint16
	ClassName  *uint16
	IconSm     uintptr
}

// tray owns the notification-area icon and the close-to-tray behaviour of
// the main window. All its window procedures run on the UI thread.
type tray struct {
	cam      *camera
	main     uintptr // the webview window
	wnd      uintptr // hidden window receiving tray messages
	icon     uintptr
	oldProc  uintptr
	created  uint32 // "TaskbarCreated": Explorer restarted, re-add the icon
	exiting  atomic.Bool
	hintOnce sync.Once

	mu  sync.Mutex
	tip string
}

var activeTray *tray // window procedures cannot carry Go state

func newTray(c *camera, mainWnd uintptr) (*tray, error) {
	t := &tray{cam: c, main: mainWnd}
	activeTray = t
	instance, _, _ := procGetModuleHandle.Call(0)
	cx, _, _ := procGetSystemMetrics.Call(smCxSmIcon)
	cy, _, _ := procGetSystemMetrics.Call(smCySmIcon)
	t.icon, _, _ = procLoadImage.Call(instance, 1, imageIcon, cx, cy, lrDefaultClr)

	class, _ := windows.UTF16PtrFromString(trayClassName)
	wc := wndClassEx{WndProc: syscall.NewCallback(trayProc), Instance: instance, ClassName: class}
	wc.Size = uint32(unsafe.Sizeof(wc))
	if r, _, err := procRegisterClassEx.Call(uintptr(unsafe.Pointer(&wc))); r == 0 {
		return nil, err
	}
	// A hidden top-level window rather than a message-only one: TrackPopupMenu
	// needs a window that can become the foreground window.
	t.wnd, _, _ = procCreateWindowEx.Call(0, uintptr(unsafe.Pointer(class)), uintptr(unsafe.Pointer(class)), 0, 0, 0, 0, 0, 0, 0, instance, 0)
	if t.wnd == 0 {
		return nil, windows.GetLastError()
	}
	created, _ := windows.UTF16PtrFromString("TaskbarCreated")
	r, _, _ := procRegisterWindowMsg.Call(uintptr(unsafe.Pointer(created)))
	t.created = uint32(r)

	t.oldProc, _, _ = procSetWindowLongPtr.Call(mainWnd, gwlpWndProc, syscall.NewCallback(mainProc))
	t.add()
	return t, nil
}

func (t *tray) data(flags uint32) notifyIconData {
	d := notifyIconData{Wnd: t.wnd, ID: 1, Flags: flags, CallbackMessage: wmTrayCB, Icon: t.icon}
	d.Size = uint32(unsafe.Sizeof(d))
	t.mu.Lock()
	tip := t.tip
	t.mu.Unlock()
	if tip == "" {
		tip = appTitle
	}
	copyUTF16(d.Tip[:], tip)
	return d
}

func (t *tray) add() {
	d := t.data(nifMessage | nifIcon | nifTip)
	if r, _, err := procShellNotifyIcon.Call(nimAdd, uintptr(unsafe.Pointer(&d))); r == 0 {
		log.Printf("tray: %v", err)
	}
}

func (t *tray) remove() {
	d := t.data(0)
	procShellNotifyIcon.Call(nimDelete, uintptr(unsafe.Pointer(&d)))
	procDestroyWindow.Call(t.wnd)
}

// setTip updates the icon's tooltip; safe from any goroutine.
func (t *tray) setTip(s string) {
	s = appTitle + "\n" + s
	t.mu.Lock()
	same := t.tip == s
	t.tip = s
	t.mu.Unlock()
	if !same {
		d := t.data(nifTip)
		procShellNotifyIcon.Call(nimModify, uintptr(unsafe.Pointer(&d)))
	}
}

// notify shows a balloon notification; safe from any goroutine.
func (t *tray) notify(title, text string, warning bool) {
	d := t.data(nifInfo)
	copyUTF16(d.InfoTitle[:], title)
	copyUTF16(d.Info[:], text)
	d.InfoFlags = niifInfo
	if warning {
		d.InfoFlags = niifWarning
	}
	procShellNotifyIcon.Call(nimModify, uintptr(unsafe.Pointer(&d)))
}

func (t *tray) visible() bool {
	r, _, _ := procIsWindowVisible.Call(t.main)
	return r != 0
}

func (t *tray) show() {
	procShowWindow.Call(t.main, swShow)
	procShowWindow.Call(t.main, swRestore)
	procSetForeground.Call(t.main)
}

func (t *tray) hide() { procShowWindow.Call(t.main, swHide) }

// exit closes the window for real, which ends the webview message loop.
func (t *tray) exit() {
	t.exiting.Store(true)
	procPostMessage.Call(t.main, wmClose, 0, 0)
}

func (t *tray) menu() {
	m, _, _ := procCreatePopupMenu.Call()
	defer procDestroyMenu.Call(m)
	add := func(id int, text string, checked bool) {
		flags := uintptr(mfString)
		if checked {
			flags |= mfChecked
		}
		s, _ := windows.UTF16PtrFromString(text)
		procAppendMenu.Call(m, flags, uintptr(id), uintptr(unsafe.Pointer(s)))
	}
	p := t.cam.current()
	add(cmdShow, msgTrayShow, false)
	if t.cam.live.Load() {
		add(cmdToggle, msgTrayStop, false)
	} else {
		add(cmdToggle, msgTrayStart, false)
	}
	add(cmdMirror, msgTrayMirror, p.Mirror)
	add(cmdAutostart, msgTrayAutostart, autostartEnabled())
	procAppendMenu.Call(m, mfSeparator, 0, 0)
	add(cmdExit, msgTrayExit, false)

	var pt struct{ X, Y int32 }
	procGetCursorPos.Call(uintptr(unsafe.Pointer(&pt)))
	procSetForeground.Call(t.wnd) // otherwise the menu does not close when clicking elsewhere
	cmd, _, _ := procTrackPopupMenu.Call(m, tpmReturnCmd|tpmRightBtn, uintptr(pt.X), uintptr(pt.Y), 0, t.wnd, 0)
	procPostMessage.Call(t.wnd, wmNull, 0, 0)

	switch cmd {
	case cmdShow:
		t.show()
	case cmdToggle:
		if t.cam.live.Load() {
			t.cam.requestStop()
		} else {
			t.cam.requestStart()
		}
	case cmdMirror:
		p.Mirror = !p.Mirror
		if err := t.cam.apply(p); err != nil {
			log.Printf("tray: %v", err)
		}
	case cmdAutostart:
		p.Autostart = !autostartEnabled()
		if err := t.cam.apply(p); err != nil {
			log.Printf("tray: %v", err)
		}
	case cmdExit:
		t.exit()
	}
}

func trayProc(hwnd uintptr, msg uint32, wp, lp uintptr) uintptr {
	if t := activeTray; t != nil {
		switch {
		case msg == wmTrayCB:
			switch uint32(lp) & 0xffff {
			case wmLButtonDbl:
				t.show()
			case wmRButtonUp:
				t.menu()
			}
			return 0
		case t.created != 0 && msg == t.created:
			t.add()
			return 0
		}
	}
	r, _, _ := procDefWindowProc.Call(hwnd, uintptr(msg), wp, lp)
	return r
}

// mainProc wraps the webview's window procedure to hide instead of close.
func mainProc(hwnd uintptr, msg uint32, wp, lp uintptr) uintptr {
	t := activeTray
	if t != nil && msg == wmClose && !t.exiting.Load() && t.cam.current().CloseToTray {
		t.hide()
		t.hintOnce.Do(func() { t.notify(appTitle, msgTrayHidden, false) })
		return 0
	}
	r, _, _ := procCallWindowProc.Call(t.oldProc, hwnd, uintptr(msg), wp, lp)
	return r
}

func copyUTF16(dst []uint16, s string) {
	u, _ := windows.UTF16FromString(s)
	if len(u) > len(dst) {
		u = append(u[:len(dst)-1], 0)
	}
	copy(dst, u)
}

// autostartCommand is what the Run key holds: this executable, starting in the tray.
func autostartCommand() (string, error) {
	exe, err := os.Executable()
	if err != nil {
		return "", err
	}
	return `"` + exe + `" --tray`, nil
}

func autostartEnabled() bool {
	k, err := registry.OpenKey(registry.CURRENT_USER, runKey, registry.QUERY_VALUE)
	if err != nil {
		return false
	}
	defer k.Close()
	v, _, err := k.GetStringValue(runValue)
	want, werr := autostartCommand()
	return err == nil && werr == nil && strings.EqualFold(v, want)
}

func setAutostart(on bool) error {
	k, _, err := registry.CreateKey(registry.CURRENT_USER, runKey, registry.SET_VALUE)
	if err != nil {
		return err
	}
	defer k.Close()
	if !on {
		if err := k.DeleteValue(runValue); err != nil && err != registry.ErrNotExist {
			return err
		}
		return nil
	}
	cmd, err := autostartCommand()
	if err != nil {
		return err
	}
	return k.SetStringValue(runValue, cmd)
}
