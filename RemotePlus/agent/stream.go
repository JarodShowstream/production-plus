package main

import (
	"context"
	"fmt"
	"log"
	"math"
	"os/exec"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"showstream/remote/internal/proto"
)

// StreamParams is what the server asked us to capture.
type StreamParams struct {
	Monitor int // -1 = primary
	Quality string
}

type attempt struct{ capture, encoder string }

// Streamer owns the ffmpeg capture process and restarts/falls back as needed.
type Streamer struct {
	a      *Agent
	mu     sync.Mutex
	gen    int
	cancel context.CancelFunc
	mon    proto.Monitor
	bad    map[attempt]time.Time
	good   *attempt
	last   *StreamParams // what is streaming now, for Restart
	noCur  bool          // someone has control: their own browser pointer is the pointer, so the video leaves it out
}

func newStreamer(a *Agent) *Streamer {
	return &Streamer{a: a, bad: map[attempt]time.Time{}}
}

// Start (re)starts capture with new parameters.
func (s *Streamer) Start(p StreamParams) {
	s.mu.Lock()
	s.gen++
	gen := s.gen
	if s.cancel != nil {
		s.cancel()
	}
	ctx, cancel := context.WithCancel(context.Background())
	s.cancel = cancel
	s.last = &p
	s.mu.Unlock()
	go s.supervise(ctx, gen, p)
}

// SetControlled hides the pointer from the video while someone has control (no double pointer),
// restarting the capture if it is running and this changes.
func (s *Streamer) SetControlled(on bool) {
	s.mu.Lock()
	changed := s.noCur != on
	s.noCur = on
	last := s.last
	s.mu.Unlock()
	if changed && last != nil {
		if sess := s.a.sess.Load(); sess != nil {
			sess.needKey.Store(true)
		}
		s.Start(*last)
	}
}

// Stop ends capture.
func (s *Streamer) Stop() {
	s.mu.Lock()
	s.gen++
	if s.cancel != nil {
		s.cancel()
		s.cancel = nil
	}
	s.last = nil
	s.mon = proto.Monitor{}
	s.mu.Unlock()
}

func (s *Streamer) isCurrent(gen int) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.gen == gen
}

// CurrentMonitor is the display being captured (zero value if none).
func (s *Streamer) CurrentMonitor() proto.Monitor {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.mon
}

func (s *Streamer) attempts(mon proto.Monitor) []attempt {
	encs := s.a.waitEncoders()
	var list []attempt
	for _, c := range captureMethods(s.a.cfg.Capture, mon) {
		for _, e := range encs {
			list = append(list, attempt{c, e})
		}
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	var out []attempt
	if s.good != nil {
		for _, at := range list {
			if at == *s.good {
				out = append(out, at)
			}
		}
	}
	for _, at := range list {
		if s.good != nil && at == *s.good {
			continue
		}
		if t, ok := s.bad[at]; ok && time.Since(t) < 2*time.Minute {
			continue
		}
		out = append(out, at)
	}
	return out
}

func (s *Streamer) markBad(at attempt) {
	s.mu.Lock()
	s.bad[at] = time.Now()
	if s.good != nil && *s.good == at {
		s.good = nil
	}
	s.mu.Unlock()
}

func (s *Streamer) markGood(at attempt) {
	s.mu.Lock()
	s.good = &at
	delete(s.bad, at)
	s.mu.Unlock()
}

func sleepCtx(ctx context.Context, d time.Duration) {
	select {
	case <-ctx.Done():
	case <-time.After(d):
	}
}

func (s *Streamer) supervise(ctx context.Context, gen int, p StreamParams) {
	q := proto.QualityByName(p.Quality)
	failures := 0
	for ctx.Err() == nil {
		mon := s.a.resolveMonitor(p.Monitor)
		s.mu.Lock()
		if s.gen == gen {
			s.mon = mon
		}
		s.mu.Unlock()
		var lastErr error
		ran := false
		for _, at := range s.attempts(mon) {
			if ctx.Err() != nil {
				return
			}
			produced, err := s.runOnce(ctx, gen, mon, q, at)
			if ctx.Err() != nil {
				return
			}
			lastErr = err
			if produced {
				ran = true
				s.markGood(at)
				break
			}
			log.Printf("capture %s + %s failed: %v", at.capture, at.encoder, err)
			s.markBad(at)
		}
		if ran {
			failures = 0
			log.Printf("capture ended (%v); restarting", lastErr)
			sleepCtx(ctx, time.Second)
			continue
		}
		failures++
		msg := "no capture method worked"
		if lastErr != nil {
			msg = lastErr.Error()
		}
		if s.isCurrent(gen) {
			s.a.sendStream(proto.StreamState{State: "error", Monitor: mon.Index, Quality: q.Name, Error: msg})
		}
		sleepCtx(ctx, time.Duration(min(failures, 5)*3)*time.Second)
		s.mu.Lock()
		s.bad = map[attempt]time.Time{} // conditions change (UAC prompt gone, display replugged): try everything again
		s.mu.Unlock()
	}
}

func (s *Streamer) runOnce(ctx context.Context, gen int, mon proto.Monitor, q proto.Quality, at attempt) (produced bool, err error) {
	outW, outH := fitSize(mon.W, mon.H, q.MaxW)
	args := []string{"-hide_banner", "-loglevel", "error", "-nostdin"}
	s.mu.Lock()
	cursor := !s.noCur
	s.mu.Unlock()
	args = append(args, captureArgs(at.capture, mon, q.FPS, outW, outH, cursor)...)
	args = append(args, encoderArgs(at.encoder, q)...)
	args = append(args, "-an", "-flush_packets", "1", "-f", "flv", "-flvflags", "no_duration_filesize", "pipe:1")

	rctx, cancel := context.WithCancel(ctx)
	defer cancel()
	cmd := exec.CommandContext(rctx, s.a.ffmpeg, args...)
	hideWindow(cmd)
	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return false, err
	}
	errTail := &tailBuffer{max: 4096}
	cmd.Stderr = errTail
	if err := cmd.Start(); err != nil {
		return false, err
	}
	log.Printf("capture start: display %d (%dx%d at %d,%d) -> %dx%d@%d via %s + %s",
		mon.Index+1, mon.W, mon.H, mon.X, mon.Y, outW, outH, q.FPS, at.capture, at.encoder)
	base := proto.StreamState{Monitor: mon.Index, Quality: q.Name, Width: outW, Height: outH, FPS: q.FPS,
		Encoder: at.encoder, Capture: at.capture}
	if s.isCurrent(gen) {
		st := base
		st.State = "starting"
		s.a.sendStream(st)
	}

	var gotKey atomic.Bool
	watchdog := time.AfterFunc(10*time.Second, func() {
		if !gotKey.Load() {
			cancel()
		}
	})
	defer watchdog.Stop()

	start := time.Now()
	var avc avcState
	if fr, ferr := newFLVReader(stdout); ferr == nil {
		for {
			tag, e := fr.Next()
			if e != nil {
				break
			}
			pkt, key, ok := avc.frame(tag, uint64(time.Since(start).Microseconds()))
			if !ok {
				continue
			}
			if !s.isCurrent(gen) {
				cancel()
				break
			}
			if !gotKey.Load() {
				if !key {
					continue
				}
				gotKey.Store(true)
				produced = true
				st := base
				st.State = "started"
				s.a.sendStream(st)
			}
			s.a.emitVideo(pkt, key)
		}
	}
	cancel()
	werr := cmd.Wait()
	if msg := strings.TrimSpace(errTail.String()); msg != "" {
		err = fmt.Errorf("%s", lastLines(msg, 3))
	} else if !gotKey.Load() && ctx.Err() == nil {
		err = fmt.Errorf("no video from ffmpeg within 10 s (%v)", werr)
	} else {
		err = werr
	}
	return produced, err
}

func fitSize(w, h, maxW int) (int, int) {
	if w <= 0 || h <= 0 {
		return 1280, 720
	}
	scale := math.Min(1, math.Min(float64(maxW)/float64(w), float64(maxW)/float64(h)))
	ow := int(math.Round(float64(w)*scale)) &^ 1
	oh := int(math.Round(float64(h)*scale)) &^ 1
	return max(ow, 2), max(oh, 2)
}

// encoderArgs returns low-latency H.264 settings: no B-frames, 2 s GOP,
// constant bitrate, Main profile (decodes everywhere, including phones).
func encoderArgs(enc string, q proto.Quality) []string {
	kbps := strconv.Itoa(q.Kbps) + "k"
	buf := strconv.Itoa(q.Kbps/2) + "k"
	rate := []string{"-g", strconv.Itoa(q.FPS * 2), "-bf", "0", "-b:v", kbps, "-maxrate", kbps, "-bufsize", buf}
	main := []string{"-profile:v", "main"}
	switch enc {
	case "h264_nvenc":
		return concat([]string{"-c:v", "h264_nvenc", "-preset", "p1", "-tune", "ll", "-rc", "cbr", "-zerolatency", "1"}, rate, main)
	case "h264_qsv":
		return concat([]string{"-c:v", "h264_qsv", "-preset", "veryfast", "-async_depth", "1"}, rate, main)
	case "h264_amf":
		return concat([]string{"-c:v", "h264_amf", "-usage", "ultralowlatency", "-quality", "speed", "-rc", "cbr"}, rate, main)
	case "h264_mf": // Windows' own Media Foundation encoder (hardware MFT if present, else software)
		return concat([]string{"-c:v", "h264_mf", "-rate_control", "cbr", "-scenario", "display_remoting"}, rate)
	case "libopenh264":
		return concat([]string{"-c:v", "libopenh264", "-allow_skip_frames", "1"}, rate)
	default:
		return concat([]string{"-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-threads", "2"}, rate, main)
	}
}

func concat(parts ...[]string) []string {
	var out []string
	for _, p := range parts {
		out = append(out, p...)
	}
	return out
}

// probeEncoders finds which H.264 encoders actually work on this machine.
func probeEncoders(ffmpeg, pref string) []string {
	// GPU encoders first, then software. The bundled LGPL ffmpeg has no libx264;
	// h264_mf / libopenh264 are its software fallbacks.
	all := []string{"h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libopenh264", "libx264"}
	cands := all
	if runtime.GOOS != "windows" {
		cands = []string{"libx264"} // dev/test builds
	}
	if pref != "" && pref != "auto" {
		// e.g. --encoder h264_qsv keeps NVENC free for vMix: the pick first,
		// then only software encoders as a fallback.
		cands = []string{pref}
		for _, e := range []string{"h264_mf", "libopenh264", "libx264"} {
			if e != pref {
				cands = append(cands, e)
			}
		}
	}
	var ok []string
	for _, e := range cands {
		args := []string{"-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi", "-i", "color=c=black:s=640x360:r=15",
			"-frames:v", "8", "-vf", "format=nv12"}
		args = append(args, encoderArgs(e, proto.Qualities[0])...)
		args = append(args, "-f", "null", "-")
		ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
		cmd := exec.CommandContext(ctx, ffmpeg, args...)
		hideWindow(cmd)
		out, err := cmd.CombinedOutput()
		cancel()
		if err == nil {
			ok = append(ok, e)
		} else {
			log.Printf("encoder %s not usable: %v %s", e, err, lastLines(strings.TrimSpace(string(out)), 1))
		}
	}
	return ok
}

// tailBuffer keeps the last max bytes written (ffmpeg stderr).
type tailBuffer struct {
	mu  sync.Mutex
	max int
	b   []byte
}

func (t *tailBuffer) Write(p []byte) (int, error) {
	t.mu.Lock()
	t.b = append(t.b, p...)
	if len(t.b) > t.max {
		t.b = append([]byte(nil), t.b[len(t.b)-t.max:]...)
	}
	t.mu.Unlock()
	return len(p), nil
}

func (t *tailBuffer) String() string {
	t.mu.Lock()
	defer t.mu.Unlock()
	return string(t.b)
}

func lastLines(s string, n int) string {
	lines := strings.Split(strings.TrimSpace(s), "\n")
	if len(lines) > n {
		lines = lines[len(lines)-n:]
	}
	return strings.TrimSpace(strings.Join(lines, " | "))
}
