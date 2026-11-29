package main

// Tunnel to a TCP port on a USB-connected iPhone through usbmuxd, which on
// Windows is the Apple Mobile Device Service listening on 127.0.0.1:27015.

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/binary"
	"encoding/xml"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/url"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

const usbmuxAddr = "127.0.0.1:27015"

const (
	muxVersion     = 1
	muxPlist       = 8
	muxHeaderSize  = 16
	muxMaxMessage  = 1 << 20
	muxDialTimeout = 3 * time.Second
)

// iphoneUSB exposes the stream port of the first USB-connected iPhone on a
// local listener and returns u rewritten to point at it. done closes the
// listener and every tunnel it opened.
func iphoneUSB(ctx context.Context, u *url.URL, muxd string) (address string, done func(), err error) {
	device, err := findIPhone(ctx, muxd)
	if err != nil {
		return "", nil, err
	}
	port := defaultPort(u)
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return "", nil, err
	}
	var (
		mu    sync.Mutex
		conns = map[net.Conn]struct{}{}
		wg    sync.WaitGroup
	)
	track := func(c net.Conn, add bool) bool {
		mu.Lock()
		defer mu.Unlock()
		if conns == nil {
			return false // already shut down
		}
		if add {
			conns[c] = struct{}{}
		} else {
			delete(conns, c)
		}
		return true
	}
	wg.Add(1)
	go func() {
		defer wg.Done()
		for {
			client, err := ln.Accept()
			if err != nil {
				return
			}
			wg.Add(1)
			go func() {
				defer wg.Done()
				defer client.Close()
				if !track(client, true) {
					return
				}
				defer track(client, false)
				phone, err := dialDevice(ctx, muxd, device, port)
				if err != nil {
					log.Printf("usbmux: %v", err)
					return
				}
				defer phone.Close()
				if !track(phone, true) {
					return
				}
				defer track(phone, false)
				pipe(client, phone)
			}()
		}
	}()
	local := *u
	local.Host = ln.Addr().String()
	return local.String(), func() {
		ln.Close()
		mu.Lock()
		for c := range conns {
			c.Close()
		}
		conns = nil
		mu.Unlock()
		wg.Wait()
	}, nil
}

// pipe copies both ways and returns when either side is finished.
func pipe(a, b net.Conn) {
	done := make(chan struct{}, 2)
	cp := func(dst, src net.Conn) {
		io.Copy(dst, src)
		done <- struct{}{}
	}
	go cp(a, b)
	go cp(b, a)
	<-done
	a.Close()
	b.Close()
	<-done
}

func findIPhone(ctx context.Context, muxd string) (int64, error) {
	conn, err := muxDial(ctx, muxd)
	if err != nil {
		return 0, fmt.Errorf("%w (%v)", errNoIPhone, err)
	}
	defer conn.Close()
	reply, err := muxRequest(conn, map[string]any{"MessageType": "ListDevices"})
	if err != nil {
		return 0, fmt.Errorf("usbmux ListDevices: %w", err)
	}
	list, _ := reply["DeviceList"].([]any)
	for _, item := range list {
		entry, _ := item.(map[string]any)
		props, _ := entry["Properties"].(map[string]any)
		if props["ConnectionType"] != "USB" {
			continue
		}
		if id, ok := props["DeviceID"].(int64); ok {
			return id, nil
		}
		if id, ok := entry["DeviceID"].(int64); ok {
			return id, nil
		}
	}
	return 0, errNoIPhone
}

func dialDevice(ctx context.Context, muxd string, device int64, port int) (net.Conn, error) {
	conn, err := muxDial(ctx, muxd)
	if err != nil {
		return nil, err
	}
	reply, err := muxRequest(conn, map[string]any{
		"MessageType": "Connect",
		"DeviceID":    device,
		"PortNumber":  int64(port&0xff)<<8 | int64(port>>8&0xff), // network byte order
	})
	if err == nil {
		if n, _ := reply["Number"].(int64); n != 0 {
			err = fmt.Errorf("phone refused connection to port %d (code %d)", port, n)
		}
	}
	if err != nil {
		conn.Close()
		return nil, err
	}
	conn.SetDeadline(time.Time{})
	return conn, nil // from here on the socket is a raw tunnel to the phone
}

func muxDial(ctx context.Context, muxd string) (net.Conn, error) {
	d := net.Dialer{Timeout: muxDialTimeout}
	conn, err := d.DialContext(ctx, "tcp", muxd)
	if err != nil {
		return nil, err
	}
	conn.SetDeadline(time.Now().Add(muxDialTimeout))
	return conn, nil
}

func muxRequest(conn net.Conn, msg map[string]any) (map[string]any, error) {
	msg["ClientVersionString"] = "AndroidCameraGo"
	msg["ProgName"] = "AndroidCameraGo"
	msg["kLibUSBMuxVersion"] = int64(3)
	if err := muxSend(conn, 1, encodePlist(msg)); err != nil {
		return nil, err
	}
	return muxReceive(conn)
}

func muxSend(w io.Writer, tag uint32, body []byte) error {
	var hdr [muxHeaderSize]byte
	binary.LittleEndian.PutUint32(hdr[0:], uint32(len(body)+muxHeaderSize))
	binary.LittleEndian.PutUint32(hdr[4:], muxVersion)
	binary.LittleEndian.PutUint32(hdr[8:], muxPlist)
	binary.LittleEndian.PutUint32(hdr[12:], tag)
	_, err := w.Write(append(hdr[:], body...))
	return err
}

func muxReceive(r io.Reader) (map[string]any, error) {
	var hdr [muxHeaderSize]byte
	if _, err := io.ReadFull(r, hdr[:]); err != nil {
		return nil, err
	}
	size := binary.LittleEndian.Uint32(hdr[0:])
	if size < muxHeaderSize || size > muxMaxMessage {
		return nil, fmt.Errorf("usbmux: bad message size %d", size)
	}
	if t := binary.LittleEndian.Uint32(hdr[8:]); t != muxPlist {
		return nil, fmt.Errorf("usbmux: unexpected message type %d", t)
	}
	body := make([]byte, size-muxHeaderSize)
	if _, err := io.ReadFull(r, body); err != nil {
		return nil, err
	}
	v, err := decodePlist(body)
	if err != nil {
		return nil, err
	}
	m, ok := v.(map[string]any)
	if !ok {
		return nil, errors.New("usbmux: reply is not a dictionary")
	}
	return m, nil
}

// encodePlist writes an XML property list. Supported values: string, int64,
// int, bool, []any and map[string]any.
func encodePlist(v map[string]any) []byte {
	var b bytes.Buffer
	b.WriteString(`<?xml version="1.0" encoding="UTF-8"?>` + "\n" +
		`<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">` + "\n" +
		`<plist version="1.0">`)
	writePlistValue(&b, v)
	b.WriteString("</plist>\n")
	return b.Bytes()
}

func writePlistValue(b *bytes.Buffer, v any) {
	switch v := v.(type) {
	case map[string]any:
		keys := make([]string, 0, len(v))
		for k := range v {
			keys = append(keys, k)
		}
		sort.Strings(keys)
		b.WriteString("<dict>")
		for _, k := range keys {
			b.WriteString("<key>")
			xml.EscapeText(b, []byte(k))
			b.WriteString("</key>")
			writePlistValue(b, v[k])
		}
		b.WriteString("</dict>")
	case []any:
		b.WriteString("<array>")
		for _, item := range v {
			writePlistValue(b, item)
		}
		b.WriteString("</array>")
	case string:
		b.WriteString("<string>")
		xml.EscapeText(b, []byte(v))
		b.WriteString("</string>")
	case int:
		fmt.Fprintf(b, "<integer>%d</integer>", v)
	case int64:
		fmt.Fprintf(b, "<integer>%d</integer>", v)
	case bool:
		if v {
			b.WriteString("<true/>")
		} else {
			b.WriteString("<false/>")
		}
	default:
		panic(fmt.Sprintf("plist: unsupported type %T", v))
	}
}

// decodePlist parses an XML property list into map[string]any, []any,
// string, int64, float64 (as string for <real>/<date>), bool and []byte.
func decodePlist(data []byte) (any, error) {
	d := xml.NewDecoder(bytes.NewReader(data))
	for {
		tok, err := d.Token()
		if err != nil {
			return nil, fmt.Errorf("plist: %w", err)
		}
		if se, ok := tok.(xml.StartElement); ok {
			if se.Name.Local != "plist" {
				return nil, fmt.Errorf("plist: unexpected root <%s>", se.Name.Local)
			}
			v, end, err := plistNext(d)
			if err != nil {
				return nil, err
			}
			if end {
				return nil, errors.New("plist: empty document")
			}
			return v, nil
		}
	}
}

// plistNext reads the next value; end is true when the enclosing element closed instead.
func plistNext(d *xml.Decoder) (v any, end bool, err error) {
	for {
		tok, err := d.Token()
		if err != nil {
			return nil, false, fmt.Errorf("plist: %w", err)
		}
		switch t := tok.(type) {
		case xml.EndElement:
			return nil, true, nil
		case xml.StartElement:
			v, err := plistElement(d, t)
			return v, false, err
		}
	}
}

func plistElement(d *xml.Decoder, se xml.StartElement) (any, error) {
	text := func() (string, error) {
		var s string
		err := d.DecodeElement(&s, &se)
		return s, err
	}
	switch se.Name.Local {
	case "dict":
		m := map[string]any{}
		for {
			k, end, err := plistNext(d)
			if err != nil {
				return nil, err
			}
			if end {
				return m, nil
			}
			key, ok := k.(plistKey)
			if !ok {
				return nil, errors.New("plist: dict entry without <key>")
			}
			v, end, err := plistNext(d)
			if err != nil {
				return nil, err
			}
			if end {
				return nil, fmt.Errorf("plist: key %q has no value", key)
			}
			m[string(key)] = v
		}
	case "array":
		list := []any{}
		for {
			v, end, err := plistNext(d)
			if err != nil {
				return nil, err
			}
			if end {
				return list, nil
			}
			list = append(list, v)
		}
	case "key":
		s, err := text()
		return plistKey(s), err
	case "string", "real", "date":
		return text()
	case "integer":
		s, err := text()
		if err != nil {
			return nil, err
		}
		return strconv.ParseInt(strings.TrimSpace(s), 10, 64)
	case "true", "false":
		return se.Name.Local == "true", d.Skip()
	case "data":
		s, err := text()
		if err != nil {
			return nil, err
		}
		return base64.StdEncoding.DecodeString(strings.Join(strings.Fields(s), ""))
	}
	return nil, fmt.Errorf("plist: unsupported element <%s>", se.Name.Local)
}

type plistKey string
