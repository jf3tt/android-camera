package main

import (
	"context"
	"io"
	"net"
	"net/url"
	"reflect"
	"testing"
	"time"
)

func TestPlistRoundTrip(t *testing.T) {
	in := map[string]any{
		"MessageType": "Connect", "DeviceID": int64(7), "Flag": true,
		"List": []any{"a<b", int64(-3), map[string]any{"k": "v"}},
	}
	out, err := decodePlist(encodePlist(in))
	if err != nil {
		t.Fatal(err)
	}
	if !reflect.DeepEqual(in, out) {
		t.Fatalf("got %#v", out)
	}
}

func TestPlistDecodeAppleReply(t *testing.T) {
	doc := `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>DeviceList</key>
	<array>
		<dict>
			<key>DeviceID</key><integer>3</integer>
			<key>Properties</key>
			<dict>
				<key>ConnectionType</key><string>USB</string>
				<key>DeviceID</key><integer>3</integer>
				<key>SerialNumber</key><string>00008030-001</string>
				<key>Blob</key><data>
				AAEC
				</data>
				<key>Speed</key><real>480.0</real>
			</dict>
		</dict>
	</array>
</dict>
</plist>`
	v, err := decodePlist([]byte(doc))
	if err != nil {
		t.Fatal(err)
	}
	props := v.(map[string]any)["DeviceList"].([]any)[0].(map[string]any)["Properties"].(map[string]any)
	if props["DeviceID"] != int64(3) || !reflect.DeepEqual(props["Blob"], []byte{0, 1, 2}) {
		t.Fatalf("got %#v", props)
	}
}

// fakeMuxd emulates usbmuxd with one USB iPhone whose port 8080 echoes data.
func fakeMuxd(t *testing.T) string {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { ln.Close() })
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			go func() {
				defer c.Close()
				req, err := muxReceive(c)
				if err != nil {
					return
				}
				switch req["MessageType"] {
				case "ListDevices":
					muxSend(c, 1, encodePlist(map[string]any{"DeviceList": []any{
						map[string]any{"DeviceID": int64(1), "Properties": map[string]any{"ConnectionType": "Network", "DeviceID": int64(1)}},
						map[string]any{"DeviceID": int64(5), "Properties": map[string]any{"ConnectionType": "USB", "DeviceID": int64(5)}},
					}}))
				case "Connect":
					ok := req["DeviceID"] == int64(5) && req["PortNumber"] == int64(0x901f) // 8080 big-endian
					code := int64(3)
					if ok {
						code = 0
					}
					muxSend(c, 1, encodePlist(map[string]any{"MessageType": "Result", "Number": code}))
					if ok {
						io.Copy(c, c)
					}
				}
			}()
		}
	}()
	return ln.Addr().String()
}

func TestIPhoneUSBTunnel(t *testing.T) {
	muxd := fakeMuxd(t)
	u, _ := url.Parse("http://user:pw@172.20.10.1:8080/video")
	addr, done, err := iphoneUSB(context.Background(), u, muxd)
	if err != nil {
		t.Fatal(err)
	}
	defer done()
	local, _ := url.Parse(addr)
	if local.Hostname() != "127.0.0.1" || local.Path != "/video" || local.User.String() != "user:pw" {
		t.Fatalf("rewritten url %s", addr)
	}
	c, err := net.DialTimeout("tcp", local.Host, time.Second)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.SetDeadline(time.Now().Add(2 * time.Second))
	c.Write([]byte("ping"))
	buf := make([]byte, 4)
	if _, err := io.ReadFull(c, buf); err != nil || string(buf) != "ping" {
		t.Fatalf("echo: %q %v", buf, err)
	}
}

func TestIPhoneUSBNoService(t *testing.T) {
	ln, _ := net.Listen("tcp", "127.0.0.1:0")
	addr := ln.Addr().String()
	ln.Close()
	u, _ := url.Parse("http://h/")
	if _, _, err := iphoneUSB(context.Background(), u, addr); err == nil {
		t.Fatal("expected error without usbmuxd")
	}
}
