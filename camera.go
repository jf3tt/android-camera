package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"log"
	"sync"
	"sync/atomic"
	"time"
)

// streamState is the lifecycle state shown to the user. The page receives it
// verbatim, so the values are part of the studio.html contract.
type streamState string

const (
	stateStopped      streamState = "stopped"
	stateConnecting   streamState = "connecting"
	stateStreaming    streamState = "streaming"
	stateReconnecting streamState = "reconnecting"
	stateIdle         streamState = "idle"
	stateError        streamState = "error"
)

type status struct {
	State streamState
	Text  string
}

// sink is the virtual camera applications read from.
type sink interface {
	send(frame []byte) // one BGR24 frame of the size the sink was opened with
	connected() bool   // whether an application currently reads the camera
	close()
}

// backend is everything platform specific the camera needs.
type backend struct {
	openSink func(w, h int) (sink, error)
	// source streams frames from the phone into out until ctx ends or the stream fails.
	source func(ctx context.Context, p preferences, out *frameOutput) error
	// persist stores accepted settings (file, autostart entry).
	persist func(old, next preferences) error
}

// timing holds the lifecycle delays; tests shorten them.
type timing struct {
	backoffBase  time.Duration // first reconnect delay, doubled per attempt
	backoffMax   time.Duration
	workedAfter  time.Duration // a stream that ran this long restarts the backoff
	idleGrace    time.Duration // unused time before PauseIdle stops the phone
	consumerPoll time.Duration
	previewEvery time.Duration // a little under one frame at 30 fps, so jitter does not halve the rate
}

var defaultTiming = timing{
	backoffBase:  2 * time.Second,
	backoffMax:   10 * time.Second,
	workedAfter:  20 * time.Second,
	idleGrace:    10 * time.Second,
	consumerPoll: 500 * time.Millisecond,
	previewEvery: 25 * time.Millisecond,
}

// camera owns the streaming lifecycle. Lifecycle changes (start, stop,
// restart) run one at a time on a worker goroutine, so callers never wait for
// the phone. Everything read by other goroutines is atomic.
type camera struct {
	be     backend
	tm     timing
	onLost func(error) // told when a stream that had delivered frames is lost

	mu       sync.Mutex
	settings preferences

	ops     chan func()
	pending atomic.Int32
	exited  chan struct{}

	// Owned by the worker goroutine.
	cancel context.CancelFunc
	done   chan struct{}

	live        atomic.Bool // a stream goroutine runs (including reconnects and pauses)
	st          atomic.Pointer[status]
	preview     atomic.Pointer[thumbnail]
	frames      chan struct{} // signalled, without blocking, when preview changes
	settingsSeq atomic.Int64  // bumped on every accepted settings change

	since    atomic.Int64 // unix nanoseconds of the current connection's first frame, 0 if none
	framesIn atomic.Int64 // monotonic: frames delivered to the virtual camera
	bytesIn  atomic.Int64 // monotonic: compressed bytes from the phone, when the source knows them
	consumer atomic.Int32 // 1 an application reads the camera, 0 none, -1 no camera open
}

func newCamera(be backend, tm timing, p preferences, onLost func(error)) *camera {
	c := &camera{
		be: be, tm: tm, onLost: onLost, settings: p,
		ops: make(chan func(), 32), exited: make(chan struct{}), frames: make(chan struct{}, 1),
	}
	c.setStatus(stateStopped, msgStopped)
	c.consumer.Store(-1)
	go c.worker()
	return c
}

func (c *camera) status() status { return *c.st.Load() }

func (c *camera) setStatus(s streamState, text string) { c.st.Store(&status{s, text}) }

func (c *camera) current() preferences {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.settings
}

// busy reports whether lifecycle operations are queued or running.
func (c *camera) busy() bool { return c.pending.Load() > 0 }

func (c *camera) requestStart() { c.enqueue(c.start) }
func (c *camera) requestStop()  { c.enqueue(c.stop) }

// close stops streaming and waits for the worker. Nothing may be requested afterwards.
func (c *camera) close() {
	c.enqueue(c.stop)
	close(c.ops)
	<-c.exited
}

func (c *camera) worker() {
	defer close(c.exited)
	for op := range c.ops {
		op()
		c.pending.Add(-1)
	}
}

func (c *camera) enqueue(op func()) {
	c.pending.Add(1)
	c.ops <- op
}

// apply validates and persists new settings, then restarts a running stream
// if a setting that affects it changed.
func (c *camera) apply(p preferences) error {
	if !p.valid() {
		return errInvalidPrefs
	}
	old := c.current()
	if err := c.be.persist(old, p); err != nil {
		return err
	}
	c.mu.Lock()
	c.settings = p
	c.mu.Unlock()
	c.settingsSeq.Add(1)
	if p.streamPart() != old.streamPart() {
		c.enqueue(func() {
			if c.running() {
				c.stop()
				c.start()
			}
		})
	}
	return nil
}

// running reports whether a stream goroutine exists. Worker only.
func (c *camera) running() bool {
	if c.done == nil {
		return false
	}
	select {
	case <-c.done:
		return false
	default:
		return true
	}
}

// start launches the stream with the current settings. Worker only.
func (c *camera) start() {
	if c.running() {
		return
	}
	p := c.current()
	c.setStatus(stateConnecting, msgConnecting)
	c.preview.Store(nil)
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	c.cancel, c.done = cancel, done
	c.live.Store(true)
	go func() {
		defer close(done)
		defer cancel()
		defer c.live.Store(false)
		c.run(ctx, p)
	}()
}

// stop ends a running stream. The status of a stream that already failed is
// kept, so the user can still read the error. Worker only.
func (c *camera) stop() {
	if c.done == nil {
		return
	}
	wasRunning := c.running()
	c.cancel()
	<-c.done
	c.cancel, c.done = nil, nil
	if wasRunning {
		c.setStatus(stateStopped, msgStopped)
		c.preview.Store(nil)
	}
}

// run streams until stopped, reconnecting after failures. The virtual camera
// outlives reconnects and pauses, so applications keep the device and only
// see the picture freeze.
func (c *camera) run(ctx context.Context, p preferences) {
	var s sink
	defer func() {
		if s != nil {
			s.close()
		}
	}()
	for attempt := 0; ; attempt++ {
		var err error
		if s == nil {
			s, err = c.openSink(ctx, p)
		}
		if err == nil {
			err = c.stream(ctx, p, s)
		}
		since := c.since.Swap(0)
		if ctx.Err() != nil {
			return // stopped on purpose; stop() sets the status
		}
		if err == nil {
			err = errStreamFinished
		}
		log.Printf("stream: %v", err)
		c.preview.Store(nil)
		if since != 0 {
			if time.Since(time.Unix(0, since)) > c.tm.workedAfter {
				attempt = 0
			}
			if c.onLost != nil {
				c.onLost(err)
			}
		}
		if !c.current().Reconnect || !retryable(err) {
			c.setStatus(stateError, msgErrorPrefix+err.Error())
			return
		}
		if !c.countdown(ctx, c.backoff(attempt), err) {
			return
		}
		c.setStatus(stateConnecting, msgConnecting)
	}
}

// openSink creates the virtual camera and keeps c.consumer current until it is closed.
func (c *camera) openSink(ctx context.Context, p preferences) (sink, error) {
	w, h, err := parseSize(p.Size)
	if err != nil {
		return nil, err
	}
	s, err := c.be.openSink(w, h)
	if err != nil {
		return nil, err
	}
	watchCtx, stopWatch := context.WithCancel(ctx)
	watched := make(chan struct{})
	go func() {
		defer close(watched)
		for {
			if s.connected() {
				c.consumer.Store(1)
			} else {
				c.consumer.Store(0)
			}
			if !sleepCtx(watchCtx, c.tm.consumerPoll) {
				return
			}
		}
	}()
	return closingSink{s, func() {
		stopWatch()
		<-watched
		c.consumer.Store(-1)
	}}, nil
}

// closingSink runs a cleanup before closing the wrapped sink.
type closingSink struct {
	sink
	before func()
}

func (s closingSink) close() {
	s.before()
	s.sink.close()
}

// stream runs the source once, or repeatedly when PauseIdle pauses it for
// lack of viewers.
func (c *camera) stream(ctx context.Context, p preferences, s sink) error {
	w, h, err := parseSize(p.Size)
	if err != nil {
		return err
	}
	inUse := func() bool { return c.consumer.Load() == 1 }
	for {
		if p.PauseIdle && !inUse() {
			c.setStatus(stateIdle, msgIdle)
			c.preview.Store(nil)
			if !waitFor(ctx, c.tm.consumerPoll, inUse) {
				return ctx.Err()
			}
			c.setStatus(stateConnecting, msgConnecting)
		}
		srcCtx, cancelSrc := context.WithCancel(ctx)
		var idled atomic.Bool
		if p.PauseIdle {
			go func() {
				// Stop the phone once nobody has used the camera for idleGrace.
				if waitFor(srcCtx, c.tm.consumerPoll, unusedFor(inUse, c.tm.idleGrace)) {
					idled.Store(true)
					cancelSrc()
				}
			}()
		}
		err := c.be.source(srcCtx, p, &frameOutput{c: c, s: s, p: p, W: w, H: h})
		cancelSrc()
		if ctx.Err() != nil || !idled.Load() {
			return err // run reads c.since to see whether the stream had worked
		}
		c.since.Store(0)
		log.Printf("no application uses the camera: pausing the phone")
	}
}

// unusedFor returns a condition that holds once inUse has been false for d.
func unusedFor(inUse func() bool, d time.Duration) func() bool {
	var since time.Time
	return func() bool {
		switch {
		case inUse():
			since = time.Time{}
		case since.IsZero():
			since = time.Now()
		default:
			return time.Since(since) >= d
		}
		return false
	}
}

// retryable is false for problems that waiting cannot fix.
func retryable(err error) bool {
	for _, fatal := range []error{errNoFFmpeg, errBadURL, errInvalidPrefs} {
		if errors.Is(err, fatal) {
			return false
		}
	}
	return true
}

// backoff doubles from backoffBase up to backoffMax.
func (c *camera) backoff(attempt int) time.Duration {
	d := c.tm.backoffBase
	for i := 0; i < attempt && d < c.tm.backoffMax; i++ {
		d *= 2
	}
	return min(d, c.tm.backoffMax)
}

// countdown shows a reconnect timer; false means the stream was stopped meanwhile.
func (c *camera) countdown(ctx context.Context, wait time.Duration, cause error) bool {
	deadline := time.Now().Add(wait)
	for left := wait; left > 0; left = time.Until(deadline) {
		secs := int((left + time.Second - 1) / time.Second)
		c.setStatus(stateReconnecting, fmt.Sprintf(msgReconnecting, secs, cause))
		if !sleepCtx(ctx, min(time.Second, left)) {
			return false
		}
	}
	return true
}

// frameOutput is where a source delivers decoded frames.
type frameOutput struct {
	c    *camera
	s    sink
	p    preferences
	W, H int // frame size the sink expects

	nextPreview time.Time
	started     bool
}

// deliver passes one W×H BGR24 frame to the virtual camera and updates the
// statistics and the preview.
func (o *frameOutput) deliver(frame []byte) {
	c := o.c
	o.s.send(frame)
	c.framesIn.Add(1)
	now := time.Now()
	if now.After(o.nextPreview) {
		c.preview.Store(makeThumbnail(frame, o.W, o.H))
		select {
		case c.frames <- struct{}{}:
		default:
		}
		o.nextPreview = now.Add(c.tm.previewEvery)
	}
	if !o.started {
		o.started = true
		c.since.Store(now.UnixNano())
		c.setStatus(stateStreaming, fmt.Sprintf(msgStreaming, o.p.Size, o.p.FPS))
	}
}

// counted wraps the compressed input so the statistics can show its bitrate.
func (o *frameOutput) counted(r io.Reader) io.Reader {
	return countingReader{r, &o.c.bytesIn}
}
