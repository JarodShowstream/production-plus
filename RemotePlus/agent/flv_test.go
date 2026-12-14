package main

import (
	"bytes"
	"os"
	"os/exec"
	"testing"

	"showstream/remote/internal/proto"
)

// Encodes a short clip with ffmpeg to FLV and checks every packet we build is
// well-formed: keyframes carry SPS+PPS, deltas don't, timestamps increase.
func TestFLVToPackets(t *testing.T) {
	if _, err := exec.LookPath("ffmpeg"); err != nil {
		t.Skip("ffmpeg not installed")
	}
	q := proto.QualityByName("low")
	args := []string{"-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=15", "-frames:v", "45",
		"-vf", "format=nv12"}
	args = append(args, encoderArgs("libx264", q)...)
	args = append(args, "-f", "flv", "-flvflags", "no_duration_filesize", "pipe:1")
	out, err := exec.Command("ffmpeg", args...).Output()
	if err != nil {
		t.Fatal(err)
	}
	fr, err := newFLVReader(bytes.NewReader(out))
	if err != nil {
		t.Fatal(err)
	}
	var avc avcState
	frames, keys := 0, 0
	var last uint64
	for {
		tag, err := fr.Next()
		if err != nil {
			break
		}
		pkt, key, ok := avc.frame(tag, uint64(frames)*66666)
		if !ok {
			continue
		}
		if pkt[0] != proto.PktVideo || (pkt[1]&1 == 1) != key {
			t.Fatal("bad header")
		}
		types := nalTypes(pkt[proto.HeaderLen:])
		if key {
			keys++
			if types[0] != 7 || types[1] != 8 || !contains(types, 5) {
				t.Fatalf("keyframe NALs %v", types)
			}
		} else if contains(types, 7) || contains(types, 5) {
			t.Fatalf("delta NALs %v", types)
		}
		ts := uint64(frames) * 66666
		if frames > 0 && ts <= last {
			t.Fatal("timestamps")
		}
		last = ts
		frames++
	}
	if frames != 45 || keys != 2 {
		t.Fatalf("frames=%d keys=%d (want 45 frames, keyframes at 0 and 30)", frames, keys)
	}
}

func nalTypes(b []byte) []int {
	var out []int
	for i := 0; i+4 < len(b); i++ {
		if b[i] == 0 && b[i+1] == 0 && b[i+2] == 0 && b[i+3] == 1 {
			out = append(out, int(b[i+4]&0x1f))
			i += 3
		}
	}
	return out
}

func contains(s []int, v int) bool {
	for _, x := range s {
		if x == v {
			return true
		}
	}
	return false
}

func TestFitSize(t *testing.T) {
	for _, c := range []struct{ w, h, max, ow, oh int }{
		{1920, 1080, 1280, 1280, 720}, {1280, 720, 1920, 1280, 720}, {2560, 1440, 960, 960, 540},
		{1080, 1920, 1280, 720, 1280}, {1366, 768, 1280, 1280, 720},
	} {
		ow, oh := fitSize(c.w, c.h, c.max)
		if ow != c.ow || oh != c.oh {
			t.Errorf("fitSize(%d,%d,%d) = %d,%d want %d,%d", c.w, c.h, c.max, ow, oh, c.ow, c.oh)
		}
	}
}

func TestFlagsAndTokenFile(t *testing.T) {
	tf := t.TempDir() + "/token.txt"
	os.WriteFile(tf, []byte("\xef\xbb\xbf  secret-token \r\n"), 0o600)
	c, ver, _, err := parseFlags([]string{"--server", "https://remote.example.com/", "--token-file", tf, "--log", t.TempDir() + "/a.log"})
	if err != nil || ver {
		t.Fatal(err)
	}
	if c.Server != "wss://remote.example.com" || c.ID == "" || c.Name == "" || c.StatusPort != 47215 {
		t.Fatalf("%+v", c)
	}
	if tok, err := readToken(c.TokenFile); err != nil || tok != "secret-token" {
		t.Fatalf("token %q %v", tok, err)
	}
	if _, ver, _, _ := parseFlags([]string{"--version"}); !ver {
		t.Fatal("--version")
	}
	if _, _, _, err := parseFlags([]string{"--server", "https://x.example"}); err == nil {
		t.Fatal("missing --token-file accepted")
	}
}
