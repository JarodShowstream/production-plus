package main

import (
	"bufio"
	"context"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"log"
	"os/exec"
	"regexp"
	"runtime"
	"strings"
	"sync"
	"time"

	"showstream/remote/internal/proto"
)

// listAudioDevices returns the DirectShow audio capture devices ffmpeg can open
// (mics, VB/Voicemeeter cables, vMix Audio buses...).
func listAudioDevices(ffmpeg string) []string {
	if ffmpeg == "" || runtime.GOOS != "windows" {
		return nil
	}
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, ffmpeg, "-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy")
	hideWindow(cmd)
	out, _ := cmd.CombinedOutput() // always "fails": dummy isn't a device
	return parseAudioDevices(string(out))
}

var dshowAudioLine = regexp.MustCompile(`"([^"]+)" \(audio\)`)

func parseAudioDevices(out string) []string {
	seen := map[string]bool{}
	var list []string
	for _, m := range dshowAudioLine.FindAllStringSubmatch(out, -1) {
		if !seen[m[1]] {
			seen[m[1]] = true
			list = append(list, m[1])
		}
	}
	return list
}

// AudioStreamer captures one audio device as Opus and sends it to the server.
type AudioStreamer struct {
	a      *Agent
	mu     sync.Mutex
	cancel context.CancelFunc
}

// Start switches to device; an empty name stops audio.
func (s *AudioStreamer) Start(device string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.cancel != nil {
		s.cancel()
		s.cancel = nil
	}
	if device == "" || s.a.ffmpeg == "" {
		return
	}
	ctx, cancel := context.WithCancel(context.Background())
	s.cancel = cancel
	go func() {
		for wait := time.Second; ctx.Err() == nil; wait = min(wait*2, 15*time.Second) {
			started := time.Now()
			err := s.runOnce(ctx, device)
			if ctx.Err() != nil {
				return
			}
			if time.Since(started) > time.Minute {
				wait = time.Second
			}
			log.Printf("audio %q ended: %v (retrying in %v)", device, err, wait)
			sleepCtx(ctx, wait)
		}
	}()
}

func (s *AudioStreamer) runOnce(ctx context.Context, device string) error {
	cmd := exec.CommandContext(ctx, s.a.ffmpeg, "-hide_banner", "-loglevel", "error", "-nostdin",
		"-f", "dshow", "-audio_buffer_size", "20", "-i", "audio="+device,
		"-vn", "-ac", "2", "-ar", "48000", "-c:a", "libopus", "-b:a", "128k", "-application", "lowdelay",
		"-frame_duration", "20", "-page_duration", "20000", "-flush_packets", "1", "-f", "ogg", "pipe:1")
	hideWindow(cmd)
	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return err
	}
	errTail := &tailBuffer{max: 2048}
	cmd.Stderr = errTail
	if err := cmd.Start(); err != nil {
		return err
	}
	log.Printf("audio start: %q", device)
	start := time.Now()
	n := 0
	rerr := readOggPackets(stdout, func(pkt []byte) {
		n++
		if n <= 2 { // OpusHead + OpusTags
			return
		}
		out := make([]byte, proto.HeaderLen+len(pkt))
		out[0] = proto.PktAudio
		binary.BigEndian.PutUint64(out[2:10], uint64(time.Since(start).Microseconds()))
		copy(out[proto.HeaderLen:], pkt)
		if sess := s.a.sess.Load(); sess != nil {
			sess.trySend(outMsg{bin: true, data: out}) // a dropped 20 ms packet is a tiny click, not a backlog
		}
	})
	werr := cmd.Wait()
	if msg := strings.TrimSpace(errTail.String()); msg != "" {
		return fmt.Errorf("%s", lastLines(msg, 2))
	}
	if rerr != nil && !errors.Is(rerr, io.EOF) {
		return rerr
	}
	return werr
}

// readOggPackets calls fn with each packet of an Ogg stream (packets may span pages).
func readOggPackets(r io.Reader, fn func([]byte)) error {
	br := bufio.NewReader(r)
	var hdr [27]byte
	var pending []byte
	for {
		if _, err := io.ReadFull(br, hdr[:]); err != nil {
			return err
		}
		if string(hdr[:4]) != "OggS" {
			return errors.New("ogg: lost sync")
		}
		lacing := make([]byte, hdr[26])
		if _, err := io.ReadFull(br, lacing); err != nil {
			return err
		}
		if hdr[5]&1 == 0 { // not a continuation: drop any half packet
			pending = pending[:0]
		}
		for _, l := range lacing {
			seg := make([]byte, l)
			if _, err := io.ReadFull(br, seg); err != nil {
				return err
			}
			pending = append(pending, seg...)
			if l < 255 {
				fn(pending)
				pending = nil
			}
		}
	}
}
