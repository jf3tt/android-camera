package main

import (
	"log"
	"math"
	"time"
)

// monitorState is what the page receives in window.onMonitor. Optional
// fields are omitted when unchanged since the previous state.
type monitorState struct {
	State    streamState  `json:"state"`
	Status   string       `json:"status"`
	Busy     bool         `json:"busy"`
	Live     bool         `json:"live"`
	Consumer int32        `json:"consumer"` // 1 in use, 0 not, -1 no camera
	Stats    *streamStats `json:"stats"`    // null while not streaming
	Phone    *phoneInfo   `json:"phone"`    // null when no phone answers

	Settings *preferences `json:"settings,omitempty"` // after a change
	Cameras  *cameraList  `json:"cameras,omitempty"`  // after a change
	Picture  *string      `json:"picture,omitempty"`  // new base64 JPEG; "" clears the preview
}

type streamStats struct {
	FPS    float64 `json:"fps"`
	Kbps   float64 `json:"kbps"` // 0 when the source cannot measure it
	Uptime int     `json:"uptime"`
}

// cameraList is the latest result of listing the phone's cameras.
type cameraList struct {
	Cameras []phoneCamera
	Error   string
	Loading bool
}

// monitor builds successive monitorStates, sending each optional part only
// when it changed.
type monitor struct {
	meter rateMeter
	seq   int64
	cams  *cameraList
	shown *thumbnail
}

func newMonitor() *monitor { return &monitor{seq: -1} }

// next returns the state to send. A new picture is included only if
// allowPicture; a cleared preview is always reported. sentPicture tells
// whether Picture carries a new frame.
func (m *monitor) next(now time.Time, c *camera, phone *phoneInfo, cams *cameraList, allowPicture bool) (s monitorState, sentPicture bool) {
	st := c.status()
	s = monitorState{
		State: st.State, Status: st.Text, Busy: c.busy(), Live: c.live.Load(),
		Consumer: c.consumer.Load(), Phone: phone,
		Stats: m.meter.sample(now, c.since.Load(), c.framesIn.Load(), c.bytesIn.Load()),
	}
	if seq := c.settingsSeq.Load(); seq != m.seq {
		m.seq = seq
		p := c.current()
		s.Settings = &p
	}
	if cams != m.cams {
		m.cams = cams
		s.Cameras = cams
	}
	if t := c.preview.Load(); t != m.shown && (allowPicture || t == nil) {
		m.shown = t
		pic := ""
		if t != nil {
			var err error
			if pic, err = t.jpegBase64(); err != nil {
				log.Printf("preview: %v", err)
				return s, false
			}
		}
		s.Picture = &pic
		sentPicture = t != nil
	}
	return s, sentPicture
}

// rateMeter turns monotonic counters into per-second rates, refreshed once a second.
type rateMeter struct {
	at            time.Time
	frames, bytes int64
	last          *streamStats
}

func (r *rateMeter) sample(now time.Time, since, frames, bytes int64) *streamStats {
	if since == 0 {
		r.last = nil
		r.at, r.frames, r.bytes = now, frames, bytes
		return nil
	}
	if r.at.IsZero() || now.Sub(r.at) >= time.Second {
		if !r.at.IsZero() {
			secs := now.Sub(r.at).Seconds()
			r.last = &streamStats{
				FPS:  math.Round(float64(frames-r.frames)/secs*10) / 10,
				Kbps: math.Round(float64(bytes-r.bytes) * 8 / secs / 1000),
			}
		}
		r.at, r.frames, r.bytes = now, frames, bytes
	}
	if r.last == nil {
		return nil
	}
	stats := *r.last
	stats.Uptime = int(now.Sub(time.Unix(0, since)).Seconds())
	return &stats
}
