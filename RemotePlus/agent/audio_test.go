package main

import (
	"bytes"
	"testing"
)

func oggPage(cont bool, segs ...[]byte) []byte {
	var lacing, body []byte
	for _, s := range segs {
		n := len(s)
		for n >= 255 {
			lacing = append(lacing, 255)
			n -= 255
		}
		lacing = append(lacing, byte(n))
		body = append(body, s...)
	}
	h := make([]byte, 27)
	copy(h, "OggS")
	if cont {
		h[5] = 1
	}
	h[26] = byte(len(lacing))
	return append(append(h, lacing...), body...)
}

func TestReadOggPackets(t *testing.T) {
	big := bytes.Repeat([]byte{7}, 300) // spans two lacing values
	var stream []byte
	stream = append(stream, oggPage(false, []byte("OpusHead"))...)
	stream = append(stream, oggPage(false, []byte("a"), big, []byte("bc"))...)
	var got [][]byte
	readOggPackets(bytes.NewReader(stream), func(p []byte) { got = append(got, append([]byte(nil), p...)) })
	if len(got) != 4 || string(got[0]) != "OpusHead" || string(got[1]) != "a" || len(got[2]) != 300 || string(got[3]) != "bc" {
		t.Fatalf("got %d packets: %q", len(got), got)
	}
}

func TestParseAudioDevices(t *testing.T) {
	out := `[in#0 @ 0] "Logi Cam" (video)
[in#0 @ 0] "Voicemeeter Out B1 (VB-Audio Voicemeeter VAIO)" (audio)
[in#0 @ 0]   Alternative name "@device_cm_{X}"
[in#0 @ 0] "NDI WEBCAM (NDI Webcam Audio)" (audio)
[in#0 @ 0] "NDI WEBCAM (NDI Webcam Audio)" (audio)`
	got := parseAudioDevices(out)
	if len(got) != 2 || got[0] != "Voicemeeter Out B1 (VB-Audio Voicemeeter VAIO)" {
		t.Fatalf("got %q", got)
	}
}
