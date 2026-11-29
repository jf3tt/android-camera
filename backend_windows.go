package main

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

// newBackend connects the camera to the phone (adb/scrcpy, iPhone streams),
// ffmpeg and the DirectShow filter DLL.
func newBackend(env environment) backend {
	return backend{
		openSink: func(w, h int) (sink, error) { return openFilterSink(env.dll, w, h) },
		source: func(ctx context.Context, p preferences, out *frameOutput) error {
			ffmpeg, err := findFFmpeg(env)
			if err != nil {
				return err
			}
			if p.Source == sourceAndroid {
				return streamAndroid(ctx, env, ffmpeg, p, out)
			}
			return streamIPhone(ctx, ffmpeg, p, out)
		},
		persist: func(_, next preferences) error {
			if next.Autostart != autostartEnabled() {
				if err := setAutostart(next.Autostart); err != nil {
					return err
				}
			}
			return savePrefs(env.prefs, next)
		},
	}
}

func streamIPhone(ctx context.Context, ffmpeg string, p preferences, out *frameOutput) error {
	u, err := cameraURL(p.Endpoint)
	if err != nil {
		return err
	}
	address := u.String()
	if p.Source == sourceIOSUSB {
		var done func()
		if address, done, err = iphoneUSB(ctx, u, usbmuxAddr); err != nil {
			return err
		}
		defer done()
	}
	var input []string
	if u.Scheme == "rtsp" {
		input = []string{"-protocol_whitelist", "rtsp,rtp,udp,tcp,tls", "-rtsp_transport", "tcp", "-timeout", "8000000"}
	} else {
		input = []string{"-protocol_whitelist", "http,https,tcp,tls", "-rw_timeout", "8000000", "-f", "mpjpeg"}
	}
	input = append(input, "-i", address)
	return decode(ctx, ffmpeg, input, nil, out, errIPhoneStream)
}

func streamAndroid(ctx context.Context, env environment, ffmpeg string, p preferences, out *frameOutput) error {
	state, err := env.runADB(ctx, "get-state")
	if err != nil {
		return fmt.Errorf("%w (%v)", errNoAndroid, err)
	}
	if state != "device" {
		return fmt.Errorf("%w (state: %s)", errNoAndroid, state)
	}
	var nonce [4]byte
	if _, err := rand.Read(nonce[:]); err != nil {
		return err
	}
	nonce[0] &= 0x7f // scid is a positive 31-bit number
	id := hex.EncodeToString(nonce[:])
	jar := "/data/local/tmp/AndroidCamera-" + id + ".jar"
	if _, err := env.runADB(ctx, "push", filepath.Join(env.runtime, "scrcpy-server"), jar); err != nil {
		return err
	}
	// The bracket keeps pkill's pattern from matching the shell running it.
	defer env.cleanupADB("shell", "rm -f "+jar+"; pkill -f '[s]cid="+id+"' || true")
	port, err := env.runADB(ctx, "forward", "tcp:0", "localabstract:scrcpy_"+id)
	if err != nil {
		return err
	}
	defer env.cleanupADB("forward", "--remove", "tcp:"+port)

	server := env.adbCommand(ctx, "shell", "CLASSPATH="+jar, "app_process", "/", "com.genymobile.scrcpy.Server", scrcpyVersion,
		"scid="+id, "tunnel_forward=true", "video_source=camera", cameraArg(p), "camera_size="+p.Size,
		"camera_fps="+p.FPS, fmt.Sprintf("video_bit_rate=%d", p.Rate*1_000_000),
		"audio=false", "control=false", "raw_stream=true", "send_dummy_byte=true", "cleanup=false")
	serverLog := newTail(4096)
	server.Stdout = io.MultiWriter(serverLog, logWriter("scrcpy-server"))
	server.Stderr = server.Stdout
	if err := server.Start(); err != nil {
		return err
	}
	serverExited := make(chan struct{})
	go func() { server.Wait(); close(serverExited) }()
	defer func() { server.Process.Kill(); <-serverExited }()

	conn, err := connectServer(ctx, "127.0.0.1:"+port, serverExited)
	if err != nil {
		if line := serverLog.LastLine(); line != "" {
			return fmt.Errorf("%w: %s", errNoStream, line)
		}
		return err
	}
	defer conn.Close()
	stopClose := context.AfterFunc(ctx, func() { conn.Close() })
	defer stopClose()
	input := []string{"-protocol_whitelist", "pipe", "-f", "h264", "-i", "pipe:0"}
	return decode(ctx, ffmpeg, input, out.counted(conn), out, errAndroidStream)
}

// cameraArg selects a specific camera when one was chosen, otherwise the facing.
func cameraArg(p preferences) string {
	if p.CameraID != "" {
		return "camera_id=" + p.CameraID
	}
	return "camera_facing=" + p.Lens
}

// connectServer waits for the scrcpy server. adb forward accepts connections
// before the server listens, so readiness is the dummy byte the server sends.
func connectServer(ctx context.Context, addr string, serverExited <-chan struct{}) (net.Conn, error) {
	deadline := time.Now().Add(10 * time.Second)
	d := net.Dialer{Timeout: time.Second}
	for time.Now().Before(deadline) {
		if conn, err := d.DialContext(ctx, "tcp", addr); err == nil {
			conn.SetReadDeadline(time.Now().Add(time.Second))
			var b [1]byte
			if _, err := io.ReadFull(conn, b[:]); err == nil && b[0] == 0 {
				conn.SetReadDeadline(time.Time{})
				return conn, nil
			}
			conn.Close()
		}
		select {
		case <-ctx.Done():
			return nil, ctx.Err()
		case <-serverExited:
			return nil, errNoStream
		case <-time.After(80 * time.Millisecond):
		}
	}
	return nil, errNoStream
}

// decode runs ffmpeg on input and delivers every decoded frame to out.
// failure is the error reported, with ffmpeg's last message, if the stream breaks.
func decode(ctx context.Context, ffmpeg string, input []string, stdin io.Reader, out *frameOutput, failure error) error {
	args := []string{"-hide_banner", "-nostats", "-loglevel", "error", "-probesize", "32", "-analyzeduration", "0",
		"-fpsprobesize", "0", "-threads", "1", "-flags", "low_delay"}
	if stdin == nil {
		args = append(args, "-nostdin")
	}
	args = append(args, input...)
	args = append(args, "-map", "0:v:0", "-an", "-vf", out.p.filters(out.W, out.H), "-pix_fmt", "bgr24",
		"-fps_mode", "passthrough", "-threads", "1", "-flush_packets", "1", "-f", "rawvideo", "pipe:1")
	proc, err := startFFmpeg(ctx, ffmpeg, args, stdin)
	if err != nil {
		return err
	}
	defer proc.finish(0)

	frame := make([]byte, out.W*out.H*3)
	for {
		if _, err := io.ReadFull(proc.stdout, frame); err != nil {
			if ctx.Err() != nil {
				return ctx.Err()
			}
			proc.finish(2 * time.Second) // collect ffmpeg's last words
			if line := proc.stderr.LastLine(); line != "" {
				return fmt.Errorf("%w: %s", failure, line)
			}
			return failure
		}
		out.deliver(frame)
	}
}

// ffmpegProcess is a running ffmpeg whose stdout is read directly.
type ffmpegProcess struct {
	cmd    *exec.Cmd
	stdout *os.File
	stderr *tail
	exited chan struct{}
}

// startFFmpeg starts ffmpeg. stdin, when set, is copied by our own goroutine
// so that waiting for ffmpeg never depends on the network connection closing.
func startFFmpeg(ctx context.Context, path string, args []string, stdin io.Reader) (*ffmpegProcess, error) {
	cmd := hidden(exec.CommandContext(ctx, path, args...))
	p := &ffmpegProcess{cmd: cmd, stderr: newTail(4096), exited: make(chan struct{})}
	cmd.Stderr = io.MultiWriter(p.stderr, logWriter("ffmpeg"))

	stdout, stdoutW, err := os.Pipe()
	if err != nil {
		return nil, err
	}
	cmd.Stdout = stdoutW
	var stdinR, stdinW *os.File
	if stdin != nil {
		if stdinR, stdinW, err = os.Pipe(); err != nil {
			stdout.Close()
			stdoutW.Close()
			return nil, err
		}
		cmd.Stdin = stdinR
	}
	err = cmd.Start()
	// The child holds its own copies; closing ours makes its exit visible as EOF / broken pipe.
	stdoutW.Close()
	if stdinR != nil {
		stdinR.Close()
	}
	if err != nil {
		stdout.Close()
		if stdinW != nil {
			stdinW.Close()
		}
		return nil, fmt.Errorf("ffmpeg: %w", err)
	}
	if stdinW != nil {
		go func() {
			io.Copy(stdinW, stdin)
			stdinW.Close()
		}()
	}
	p.stdout = stdout
	go func() { cmd.Wait(); close(p.exited) }()
	return p, nil
}

// finish lets ffmpeg exit on its own for up to grace, then kills it. It may be called more than once.
func (p *ffmpegProcess) finish(grace time.Duration) {
	select {
	case <-p.exited:
	case <-time.After(grace):
		p.cmd.Process.Kill()
		<-p.exited
	}
	p.stdout.Close()
}

// filterSink is one session with the virtual camera filter DLL (softcam).
type filterSink struct {
	lib                  *windows.DLL
	del, push, isConnect *windows.Proc
	handle               uintptr
}

func openFilterSink(dll string, w, h int) (sink, error) {
	lib, err := windows.LoadDLL(dll)
	if err != nil {
		return nil, err
	}
	s := &filterSink{lib: lib}
	var create *windows.Proc
	for name, proc := range map[string]**windows.Proc{
		"scCreateCamera": &create, "scDeleteCamera": &s.del, "scSendFrame": &s.push, "scIsConnected": &s.isConnect,
	} {
		if *proc, err = lib.FindProc(name); err != nil {
			lib.Release()
			return nil, err
		}
	}
	if s.handle, _, _ = create.Call(uintptr(w), uintptr(h), 0); s.handle == 0 {
		lib.Release()
		return nil, errCameraBusy
	}
	return s, nil
}

func (s *filterSink) send(frame []byte) {
	s.push.Call(s.handle, uintptr(unsafe.Pointer(&frame[0])))
}

func (s *filterSink) connected() bool {
	r, _, _ := s.isConnect.Call(s.handle)
	return r&0xff != 0 // C++ bool is returned in AL
}

func (s *filterSink) close() {
	s.del.Call(s.handle)
	s.lib.Release()
}
