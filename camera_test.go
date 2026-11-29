package main

import (
	"context"
	"errors"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// fakeSink records frames and lets tests decide whether an application watches.
type fakeSink struct {
	frames  atomic.Int64
	watched atomic.Bool
	closed  atomic.Int32
}

func (s *fakeSink) send([]byte)     { s.frames.Add(1) }
func (s *fakeSink) connected() bool { return s.watched.Load() }
func (s *fakeSink) close()          { s.closed.Add(1) }

// rig is a camera on a fake backend. Each call to the source runs the next
// script step; the last step repeats.
type rig struct {
	t       *testing.T
	cam     *camera
	sink    *fakeSink
	opens   atomic.Int32
	calls   atomic.Int32
	lost    atomic.Int32
	mu      sync.Mutex
	steps   []func(ctx context.Context, out *frameOutput) error
	saved   []preferences
	persist error
}

// streamFor delivers frames until ctx ends (nil) or until n frames were sent (fail).
func streamFor(n int, fail error) func(ctx context.Context, out *frameOutput) error {
	return func(ctx context.Context, out *frameOutput) error {
		frame := make([]byte, out.W*out.H*3)
		for i := 0; n < 0 || i < n; i++ {
			if ctx.Err() != nil {
				return ctx.Err()
			}
			out.deliver(frame)
			time.Sleep(2 * time.Millisecond)
		}
		return fail
	}
}

func failWith(err error) func(context.Context, *frameOutput) error {
	return func(context.Context, *frameOutput) error { return err }
}

var testTiming = timing{
	backoffBase:  20 * time.Millisecond,
	backoffMax:   40 * time.Millisecond,
	workedAfter:  time.Hour,
	idleGrace:    60 * time.Millisecond,
	consumerPoll: 5 * time.Millisecond,
	previewEvery: 25 * time.Millisecond,
}

func newRig(t *testing.T, p preferences, steps ...func(context.Context, *frameOutput) error) *rig {
	r := &rig{t: t, sink: &fakeSink{}, steps: steps}
	be := backend{
		openSink: func(w, h int) (sink, error) {
			r.opens.Add(1)
			return r.sink, nil
		},
		source: func(ctx context.Context, p preferences, out *frameOutput) error {
			i := int(r.calls.Add(1)) - 1
			r.mu.Lock()
			step := r.steps[min(i, len(r.steps)-1)]
			r.mu.Unlock()
			return step(ctx, out)
		},
		persist: func(_, next preferences) error {
			r.mu.Lock()
			defer r.mu.Unlock()
			r.saved = append(r.saved, next)
			return r.persist
		},
	}
	r.cam = newCamera(be, testTiming, p, func(error) { r.lost.Add(1) })
	t.Cleanup(r.cam.close)
	return r
}

func (r *rig) waitState(want streamState) {
	r.t.Helper()
	r.waitFor(func() bool { return r.cam.status().State == want }, "state "+string(want))
}

func (r *rig) waitFor(cond func() bool, what string) {
	r.t.Helper()
	deadline := time.Now().Add(3 * time.Second)
	for !cond() {
		if time.Now().After(deadline) {
			r.t.Fatalf("timed out waiting for %s; state %+v", what, r.cam.status())
		}
		time.Sleep(time.Millisecond)
	}
}

func TestStartStreamStop(t *testing.T) {
	r := newRig(t, defaults, streamFor(-1, nil))
	r.cam.requestStart()
	r.waitState(stateStreaming)
	r.waitFor(func() bool { return r.cam.preview.Load() != nil && r.sink.frames.Load() > 3 }, "frames and preview")
	if r.cam.since.Load() == 0 {
		t.Error("since must be set while streaming")
	}
	r.cam.requestStop()
	r.waitState(stateStopped)
	r.waitFor(func() bool { return !r.cam.live.Load() && r.sink.closed.Load() == 1 }, "sink closed")
	if r.cam.preview.Load() != nil || r.cam.consumer.Load() != -1 {
		t.Error("stop must clear the preview and the consumer state")
	}
}

func TestReconnectKeepsTheSink(t *testing.T) {
	broken := errors.New("cable pulled")
	r := newRig(t, defaults, streamFor(3, broken), failWith(broken), streamFor(-1, nil))
	r.cam.requestStart()
	r.waitState(stateReconnecting)
	r.waitFor(func() bool { return r.calls.Load() >= 3 && r.cam.status().State == stateStreaming }, "third attempt streams")
	if n := r.opens.Load(); n != 1 {
		t.Errorf("virtual camera opened %d times, want 1 across reconnects", n)
	}
	if n := r.lost.Load(); n != 1 {
		t.Errorf("onLost called %d times, want 1 (only the stream that had frames)", n)
	}
	if r.sink.closed.Load() != 0 {
		t.Error("sink closed during reconnect")
	}
}

func TestFatalErrorDoesNotRetry(t *testing.T) {
	r := newRig(t, defaults, failWith(errNoFFmpeg))
	r.cam.requestStart()
	r.waitState(stateError)
	r.waitFor(func() bool { return !r.cam.live.Load() }, "stream goroutine to end")
	time.Sleep(3 * testTiming.backoffMax)
	if n := r.calls.Load(); n != 1 {
		t.Errorf("source called %d times, want 1", n)
	}
}

func TestReconnectDisabled(t *testing.T) {
	p := defaults
	p.Reconnect = false
	r := newRig(t, p, failWith(errors.New("gone")))
	r.cam.requestStart()
	r.waitState(stateError)
	if got := r.cam.status().Text; got != msgErrorPrefix+"gone" {
		t.Errorf("status %q", got)
	}
}

func TestStopDuringCountdown(t *testing.T) {
	r := newRig(t, defaults, failWith(errors.New("gone")))
	r.cam.tm.backoffBase, r.cam.tm.backoffMax = time.Hour, time.Hour
	r.cam.requestStart()
	r.waitState(stateReconnecting)
	r.cam.requestStop()
	r.waitState(stateStopped)
	r.waitFor(func() bool { return !r.cam.live.Load() }, "stream goroutine to end")
}

func TestPauseWhenUnused(t *testing.T) {
	p := defaults
	p.PauseIdle = true
	r := newRig(t, p, streamFor(-1, nil))
	r.cam.requestStart()
	r.waitState(stateIdle)
	time.Sleep(30 * time.Millisecond)
	if r.calls.Load() != 0 {
		t.Fatal("phone started without a viewer")
	}
	r.sink.watched.Store(true)
	r.waitState(stateStreaming)
	r.sink.watched.Store(false)
	r.waitState(stateIdle) // after idleGrace
	if r.calls.Load() != 1 || r.opens.Load() != 1 {
		t.Errorf("calls=%d opens=%d, want 1 and 1", r.calls.Load(), r.opens.Load())
	}
	if r.lost.Load() != 0 {
		t.Error("a pause is not a lost stream")
	}
	r.sink.watched.Store(true)
	r.waitFor(func() bool { return r.calls.Load() == 2 && r.cam.status().State == stateStreaming }, "resume")
}

func TestApplyRestartsOnlyForStreamSettings(t *testing.T) {
	r := newRig(t, defaults, streamFor(-1, nil))
	r.cam.requestStart()
	r.waitState(stateStreaming)

	p := r.cam.current()
	p.CloseToTray = !p.CloseToTray
	if err := r.cam.apply(p); err != nil {
		t.Fatal(err)
	}
	time.Sleep(20 * time.Millisecond)
	if r.calls.Load() != 1 {
		t.Fatal("an app-only setting restarted the stream")
	}

	p.Mirror = !p.Mirror
	if err := r.cam.apply(p); err != nil {
		t.Fatal(err)
	}
	r.waitFor(func() bool { return r.calls.Load() == 2 && r.cam.status().State == stateStreaming }, "restart")
	if r.cam.current() != p || r.cam.settingsSeq.Load() != 2 || len(r.saved) != 2 {
		t.Errorf("settings %+v seq %d saved %d", r.cam.current(), r.cam.settingsSeq.Load(), len(r.saved))
	}
}

func TestApplyRejectsInvalidAndPersistFailure(t *testing.T) {
	r := newRig(t, defaults, streamFor(-1, nil))
	bad := defaults
	bad.Zoom = 1000
	if err := r.cam.apply(bad); !errors.Is(err, errInvalidPrefs) || len(r.saved) != 0 {
		t.Fatalf("invalid settings: err %v, saved %d", err, len(r.saved))
	}
	r.persist = errors.New("disk full")
	p := defaults
	p.Mirror = true
	if err := r.cam.apply(p); err == nil || r.cam.current().Mirror {
		t.Fatal("a failed save must not change the settings")
	}
}

func TestBackoff(t *testing.T) {
	c := &camera{tm: defaultTiming}
	var got []time.Duration
	for i := 0; i < 6; i++ {
		got = append(got, c.backoff(i))
	}
	want := []time.Duration{2 * time.Second, 4 * time.Second, 8 * time.Second, 10 * time.Second, 10 * time.Second, 10 * time.Second}
	for i := range want {
		if got[i] != want[i] {
			t.Fatalf("backoff = %v, want %v", got, want)
		}
	}
}

func TestUnusedFor(t *testing.T) {
	var inUse atomic.Bool
	cond := unusedFor(inUse.Load, 20*time.Millisecond)
	if cond() {
		t.Fatal("first observation only starts the clock")
	}
	time.Sleep(25 * time.Millisecond)
	if !cond() {
		t.Fatal("unused long enough")
	}
	inUse.Store(true)
	if cond() {
		t.Fatal("in use resets the clock")
	}
	inUse.Store(false)
	if cond() {
		t.Fatal("clock restarted")
	}
}
