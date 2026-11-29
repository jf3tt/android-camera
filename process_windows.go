package main

import (
	"context"
	"fmt"
	"io"
	"log"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"syscall"
	"time"

	"golang.org/x/sys/windows"
)

// environment holds the tool locations resolved at startup.
type environment struct {
	base    string // %LOCALAPPDATA%\AndroidCameraGo
	runtime string // extracted scrcpy bundle
	dll     string // registered DirectShow filter
	adb     string
	prefs   string // settings.json
}

// hidden keeps console tools from flashing a window.
func hidden(cmd *exec.Cmd) *exec.Cmd {
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true, CreationFlags: windows.CREATE_NO_WINDOW}
	return cmd
}

// adbPath prefers an adb chosen explicitly through %ADB%, otherwise the one
// bundled with scrcpy, which always matches the server version.
func adbPath(runtimeDir string) string {
	if p := os.Getenv("ADB"); p != "" {
		if st, err := os.Stat(p); err == nil && !st.IsDir() {
			return p
		}
		log.Printf("ignoring ADB=%s: not a file", p)
	}
	return filepath.Join(runtimeDir, "adb.exe")
}

func (env environment) adbCommand(ctx context.Context, args ...string) *exec.Cmd {
	return hidden(exec.CommandContext(ctx, env.adb, append([]string{"-d"}, args...)...))
}

func (env environment) runADB(ctx context.Context, args ...string) (string, error) {
	out, err := env.adbCommand(ctx, args...).CombinedOutput()
	text := strings.TrimSpace(string(out))
	if err != nil {
		if text == "" {
			return "", fmt.Errorf("adb %s: %w", args[0], err)
		}
		return "", fmt.Errorf("adb %s: %s", args[0], text)
	}
	return text, nil
}

// cleanupADB runs a best-effort command that must not hang shutdown.
func (env environment) cleanupADB(args ...string) {
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	if _, err := env.runADB(ctx, args...); err != nil {
		log.Printf("cleanup: %v", err)
	}
}

// findFFmpeg looks, in order, at %ANDROIDCAMERA_FFMPEG%, next to the
// executable, inside the bundle and on PATH.
func findFFmpeg(env environment) (string, error) {
	var candidates []string
	if p := os.Getenv("ANDROIDCAMERA_FFMPEG"); p != "" {
		candidates = append(candidates, p)
	}
	if exe, err := os.Executable(); err == nil {
		candidates = append(candidates, filepath.Join(filepath.Dir(exe), "ffmpeg.exe"))
	}
	candidates = append(candidates, filepath.Join(env.runtime, "ffmpeg.exe"))
	for _, p := range candidates {
		if st, err := os.Stat(p); err == nil && !st.IsDir() {
			return p, nil
		}
	}
	if p, err := exec.LookPath("ffmpeg.exe"); err == nil {
		return p, nil
	}
	return "", errNoFFmpeg
}

// logWriter forwards a child process's output to the log file.
type logWriter string

func (w logWriter) Write(p []byte) (int, error) {
	for _, line := range strings.Split(strings.TrimRight(string(p), "\r\n"), "\n") {
		if line = strings.TrimSpace(line); line != "" {
			log.Printf("%s: %s", string(w), line)
		}
	}
	return len(p), nil
}

// openLog sends the log to a file in the cache directory, keeping one previous copy.
func openLog(base string) (io.Closer, error) {
	path := filepath.Join(base, "androidcamera.log")
	if st, err := os.Stat(path); err == nil && st.Size() > 1<<20 {
		os.Rename(path, path+".old")
	}
	f, err := os.OpenFile(path, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600)
	if err != nil {
		return nil, err
	}
	log.SetOutput(f)
	log.SetFlags(log.LstdFlags | log.Lmicroseconds)
	return f, nil
}
