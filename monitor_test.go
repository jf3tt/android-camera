package main

import (
	"encoding/json"
	"strings"
	"testing"
	"time"
)

func TestRateMeterNeverNegativeAcrossReconnect(t *testing.T) {
	var m rateMeter
	t0 := time.Unix(1000, 0)
	since := t0.UnixNano()
	if m.sample(t0, since, 0, 0) != nil {
		t.Fatal("no rate before one second has passed")
	}
	s := m.sample(t0.Add(time.Second), since, 30, 1_000_000)
	if s == nil || s.FPS != 30 || s.Kbps != 8000 || s.Uptime != 1 {
		t.Fatalf("got %+v", s)
	}
	// Reconnect: not streaming for a while, counters keep growing.
	if m.sample(t0.Add(2*time.Second), 0, 40, 1_200_000) != nil {
		t.Fatal("no stats while not streaming")
	}
	since2 := t0.Add(2500 * time.Millisecond).UnixNano()
	m.sample(t0.Add(2600*time.Millisecond), since2, 45, 1_300_000)
	s = m.sample(t0.Add(3*time.Second), since2, 55, 1_400_000)
	if s == nil || s.FPS < 0 || s.Kbps < 0 {
		t.Fatalf("negative rate after reconnect: %+v", s)
	}
}

func TestMonitorSendsChangesOnly(t *testing.T) {
	r := newRig(t, defaults, streamFor(-1, nil))
	m := newMonitor()
	now := time.Now()

	first, sent := m.next(now, r.cam, nil, nil, true)
	if first.Settings == nil || first.Picture != nil || sent || first.State != stateStopped {
		t.Fatalf("first state: %+v", first)
	}
	again, _ := m.next(now, r.cam, nil, nil, true)
	if again.Settings != nil {
		t.Error("settings resent without a change")
	}

	r.cam.requestStart()
	r.waitFor(func() bool { return r.cam.preview.Load() != nil }, "preview")
	if s, sent := m.next(now, r.cam, nil, nil, false); s.Picture != nil || sent {
		t.Error("picture sent although not allowed")
	}
	s, sent := m.next(now, r.cam, nil, nil, true)
	if s.Picture == nil || *s.Picture == "" || !sent {
		t.Fatal("new picture expected")
	}

	r.cam.requestStop()
	r.waitState(stateStopped)
	s, sent = m.next(now, r.cam, nil, nil, false)
	if s.Picture == nil || *s.Picture != "" || sent {
		t.Fatalf("a cleared preview must be reported even when pictures are not allowed: %+v", s.Picture)
	}

	cams := &cameraList{Loading: true}
	if s, _ := m.next(now, r.cam, nil, cams, true); s.Cameras != cams {
		t.Error("camera list change not sent")
	}
	if s, _ := m.next(now, r.cam, nil, cams, true); s.Cameras != nil {
		t.Error("camera list resent")
	}
}

func TestMonitorJSONContract(t *testing.T) {
	b, _ := json.Marshal(monitorState{State: stateIdle, Status: msgIdle, Consumer: -1})
	js := string(b)
	for _, want := range []string{`"state":"idle"`, `"stats":null`, `"phone":null`, `"consumer":-1`} {
		if !strings.Contains(js, want) {
			t.Errorf("missing %s in %s", want, js)
		}
	}
	for _, absent := range []string{"settings", "cameras", "picture"} {
		if strings.Contains(js, absent) {
			t.Errorf("unchanged %s must be omitted: %s", absent, js)
		}
	}
}
