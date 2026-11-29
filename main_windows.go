// Command androidcamera turns an Android phone (over USB) or an iPhone (Wi-Fi
// or USB stream) into a Windows webcam. See README.md for building.
package main

import (
	"errors"
	"fmt"
	"log"
	"os"
	"path/filepath"
	"runtime"
	"strings"

	"golang.org/x/sys/windows"
)

// The webview must live on the process's main thread.
func init() { runtime.LockOSThread() }

func main() {
	if err := run(os.Args[1:]); err != nil {
		log.Printf("fatal: %v", err)
		alert(err.Error(), windows.MB_ICONERROR)
		os.Exit(1)
	}
}

func run(args []string) error {
	mode := ""
	if len(args) > 1 {
		return userError(msgUsage)
	}
	if len(args) == 1 {
		mode = args[0]
		if mode != "--check" && mode != "--unregister" && mode != "--tray" {
			return userError(msgUsage)
		}
	}
	cache, err := os.UserCacheDir()
	if err != nil {
		return err
	}
	config, err := os.UserConfigDir()
	if err != nil {
		return err
	}
	env := environment{
		base:  filepath.Join(cache, "AndroidCameraGo"),
		prefs: filepath.Join(config, "AndroidCameraGo", "settings.json"),
	}
	if err := os.MkdirAll(env.base, 0o700); err != nil {
		return err
	}
	if f, err := openLog(env.base); err == nil {
		defer f.Close()
	}

	if mode == "--unregister" {
		if err := errors.Join(unregister(env.base), setAutostart(false)); err != nil {
			return err
		}
		alert(msgUnregistered, windows.MB_ICONINFORMATION)
		return nil
	}
	if mode == "" || mode == "--tray" {
		// Before touching files or the registry, so a second launch only focuses the window.
		release, err := singleInstance()
		if err != nil {
			return err
		}
		if release == nil {
			return nil
		}
		defer release()
	}

	if env.runtime, err = runtimeDir(env.base); err != nil {
		return err
	}
	env.adb = adbPath(env.runtime)
	if mode == "--check" {
		return listCameras(env)
	}
	if env.dll, err = installFilter(env.base); err != nil {
		return err
	}
	return gui(env, mode == "--tray")
}

// listCameras shows scrcpy's camera list in a message box: a GUI-subsystem
// executable has no console to print to.
func listCameras(env environment) error {
	text, err := scrcpyList(env, "--list-cameras")
	text = strings.TrimSpace(text)
	if err != nil {
		return fmt.Errorf("%w\n\n%s", err, text)
	}
	if text == "" {
		text = msgCheckEmpty
	}
	alert(msgCheckTitle+"\n\n"+text, windows.MB_ICONINFORMATION)
	return nil
}

func alert(text string, icon uint32) {
	msg, _ := windows.UTF16PtrFromString(text)
	title, _ := windows.UTF16PtrFromString(appTitle)
	windows.MessageBox(0, msg, title, icon|windows.MB_OK)
}
