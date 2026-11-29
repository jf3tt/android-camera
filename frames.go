package main

import (
	"bytes"
	"encoding/base64"
	"image"
	"image/jpeg"
)

// previewMaxWidth bounds the preview: about the size it is shown at in the window.
const previewMaxWidth = 960

// thumbnail is a reduced BGR24 copy of a frame for the settings window.
type thumbnail struct {
	pix  []byte
	w, h int
}

// previewScale is the integer reduction factor for a w-wide frame.
func previewScale(w int) int {
	return max(1, (w+previewMaxWidth-1)/previewMaxWidth)
}

func previewSize(w, h int) (int, int) {
	f := previewScale(w)
	return w / f, h / f
}

// makeThumbnail reduces a BGR24 frame by averaging f×f blocks. Averaging,
// unlike picking every f-th pixel, smooths sensor noise and edges instead of
// turning them into grain.
func makeThumbnail(frame []byte, w, h int) *thumbnail {
	f := previewScale(w)
	tw, th := w/f, h/f
	t := &thumbnail{pix: make([]byte, tw*th*3), w: tw, h: th}
	if f == 2 {
		halve(frame, t.pix, w, tw, th)
		return t
	}
	area := f * f
	for y := 0; y < th; y++ {
		out := t.pix[3*y*tw : 3*(y+1)*tw]
		for x := 0; x < tw; x++ {
			var b, g, r int
			for dy := 0; dy < f; dy++ {
				row := frame[3*((y*f+dy)*w+x*f):]
				for dx := 0; dx < 3*f; dx += 3 {
					b += int(row[dx])
					g += int(row[dx+1])
					r += int(row[dx+2])
				}
			}
			out[3*x] = byte(b / area)
			out[3*x+1] = byte(g / area)
			out[3*x+2] = byte(r / area)
		}
	}
	return t
}

// halve is makeThumbnail for the common 2×2 case (720p and 1080p), written
// with plain row slices so the compiler can drop most bounds checks.
func halve(frame, out []byte, w, tw, th int) {
	stride := 3 * w
	for y := 0; y < th; y++ {
		top := frame[2*y*stride : 2*y*stride+stride]
		bot := frame[(2*y+1)*stride : (2*y+1)*stride+stride]
		dst := out[3*y*tw : 3*(y+1)*tw]
		for x, i := 0, 0; x+2 < len(dst)+1; x, i = x+3, i+6 {
			_ = top[i+5]
			_ = bot[i+5]
			dst[x] = byte((uint(top[i]) + uint(top[i+3]) + uint(bot[i]) + uint(bot[i+3]) + 2) >> 2)
			dst[x+1] = byte((uint(top[i+1]) + uint(top[i+4]) + uint(bot[i+1]) + uint(bot[i+4]) + 2) >> 2)
			dst[x+2] = byte((uint(top[i+2]) + uint(top[i+5]) + uint(bot[i+2]) + uint(bot[i+5]) + 2) >> 2)
		}
	}
}

// jpegBase64 encodes the thumbnail for an <img src="data:..."> in the UI.
func (t *thumbnail) jpegBase64() (string, error) {
	rgba := image.NewRGBA(image.Rect(0, 0, t.w, t.h))
	for i, j := 0, 0; i < len(t.pix); i, j = i+3, j+4 {
		rgba.Pix[j] = t.pix[i+2]
		rgba.Pix[j+1] = t.pix[i+1]
		rgba.Pix[j+2] = t.pix[i]
		rgba.Pix[j+3] = 255
	}
	var b bytes.Buffer
	if err := jpeg.Encode(&b, rgba, &jpeg.Options{Quality: 85}); err != nil {
		return "", err
	}
	return base64.StdEncoding.EncodeToString(b.Bytes()), nil
}
