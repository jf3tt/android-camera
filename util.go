package main

import (
	"context"
	"io"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// tail keeps the last bytes written to it, to quote a child process's
// diagnostics in an error message.
type tail struct {
	mu  sync.Mutex
	buf []byte
	max int
}

func newTail(max int) *tail { return &tail{max: max} }

func (t *tail) Write(p []byte) (int, error) {
	t.mu.Lock()
	defer t.mu.Unlock()
	t.buf = append(t.buf, p...)
	if over := len(t.buf) - t.max; over > 0 {
		t.buf = append(t.buf[:0], t.buf[over:]...)
	}
	return len(p), nil
}

// LastLine returns the last non-empty line written.
func (t *tail) LastLine() string {
	t.mu.Lock()
	defer t.mu.Unlock()
	return lastLine(string(t.buf))
}

// lastLine returns the last non-empty line of s, trimmed.
func lastLine(s string) string {
	lines := strings.Split(strings.TrimSpace(s), "\n")
	return strings.TrimSpace(lines[len(lines)-1])
}

// countingReader adds the bytes read to n.
type countingReader struct {
	r io.Reader
	n *atomic.Int64
}

func (cr countingReader) Read(b []byte) (int, error) {
	k, err := cr.r.Read(b)
	cr.n.Add(int64(k))
	return k, err
}

// sleepCtx waits for d; false means ctx ended first.
func sleepCtx(ctx context.Context, d time.Duration) bool {
	t := time.NewTimer(d)
	defer t.Stop()
	select {
	case <-ctx.Done():
		return false
	case <-t.C:
		return true
	}
}

// waitFor polls cond every interval until it holds (true) or ctx ends (false).
func waitFor(ctx context.Context, interval time.Duration, cond func() bool) bool {
	for !cond() {
		if !sleepCtx(ctx, interval) {
			return false
		}
	}
	return true
}
