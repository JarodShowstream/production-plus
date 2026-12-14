package main

import (
	"context"
	"crypto/tls"
	"encoding/json"
	"fmt"
	"log"
	"math/rand"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"sync"
	"sync/atomic"
	"time"

	"showstream/remote/internal/proto"
	"showstream/remote/internal/ws"
)

type outMsg struct {
	bin  bool
	data []byte
}

// session is one live connection to the server.
type session struct {
	c       *ws.Conn
	send    chan outMsg
	done    chan struct{}
	once    sync.Once
	needKey atomic.Bool
}

func (s *session) writer() {
	for {
		select {
		case m := <-s.send:
			s.c.SetWriteDeadline(time.Now().Add(20 * time.Second))
			op := ws.OpText
			if m.bin {
				op = ws.OpBinary
			}
			if err := s.c.WriteMessage(op, m.data); err != nil {
				s.close()
				return
			}
		case <-s.done:
			return
		}
	}
}

// sendJSON queues a control message, waiting briefly if the queue is full.
func (s *session) sendJSON(v any) {
	b, err := json.Marshal(v)
	if err != nil {
		return
	}
	select {
	case s.send <- outMsg{data: b}:
	case <-s.done:
	case <-time.After(2 * time.Second):
	}
}

func (s *session) trySend(m outMsg) bool {
	select {
	case <-s.done:
		return false
	default:
	}
	select {
	case s.send <- m:
		return true
	default:
		return false
	}
}

func (s *session) close() {
	s.once.Do(func() {
		close(s.done)
		s.c.Close()
	})
}

// Agent is the whole agent process.
type Agent struct {
	cfg      Config
	ffmpeg   string
	streamer *Streamer
	audio    *AudioStreamer
	input    *Injector
	sess     atomic.Pointer[session]
	drops    atomic.Int64
	vmix     *http.Client

	encMu    sync.Mutex
	encoders []string
	encOnce  sync.Once

	audioOnce sync.Once
	audioDevs []string

	viewMu  sync.Mutex
	viewers []viewerInfo

	monMu    sync.Mutex
	monitors []proto.Monitor
	monAt    time.Time
}

func newAgent(cfg Config) *Agent {
	a := &Agent{cfg: cfg, vmix: &http.Client{Timeout: 900 * time.Millisecond}}
	a.ffmpeg = findFFmpeg(cfg.FFmpeg)
	a.streamer = newStreamer(a)
	a.audio = &AudioStreamer{a: a}
	a.input = newInjector()
	return a
}

// viewerInfo is who the server says is watching this machine.
type viewerInfo struct {
	User    string `json:"user"`
	Control bool   `json:"control"`
}

// findFFmpeg uses the ffmpeg bundled next to the agent (ffmpeg\ffmpeg.exe,
// ffmpeg\bin\ffmpeg.exe or ffmpeg.exe), or the --ffmpeg override.
func findFFmpeg(configured string) string {
	if configured != "" {
		if _, err := os.Stat(configured); err == nil {
			return configured
		}
		log.Printf("--ffmpeg %q not found; looking next to the agent", configured)
	}
	name := "ffmpeg"
	if runtime.GOOS == "windows" {
		name = "ffmpeg.exe"
	}
	for _, c := range []string{
		filepath.Join(exeDir(), "ffmpeg", name),
		filepath.Join(exeDir(), "ffmpeg", "bin", name),
		filepath.Join(exeDir(), name),
	} {
		if st, err := os.Stat(c); err == nil && !st.IsDir() {
			return c
		}
	}
	if runtime.GOOS != "windows" { // dev/test builds use the system ffmpeg
		if p, err := exec.LookPath(name); err == nil {
			return p
		}
	}
	return ""
}

// waitEncoders probes the encoders on first use only, so an idle agent never
// touches the GPU.
func (a *Agent) waitEncoders() []string {
	a.encOnce.Do(func() {
		var encs []string
		if a.ffmpeg != "" {
			encs = probeEncoders(a.ffmpeg, a.cfg.Encoder)
		}
		log.Printf("usable encoders: %v", encs)
		a.encMu.Lock()
		a.encoders = encs
		a.encMu.Unlock()
	})
	a.encMu.Lock()
	defer a.encMu.Unlock()
	return append([]string(nil), a.encoders...)
}

func (a *Agent) getMonitors(fresh bool) []proto.Monitor {
	a.monMu.Lock()
	defer a.monMu.Unlock()
	if fresh || a.monitors == nil || time.Since(a.monAt) > 10*time.Second {
		if m := listMonitors(); len(m) > 0 {
			a.monitors = m
		}
		a.monAt = time.Now()
	}
	return append([]proto.Monitor(nil), a.monitors...)
}

// resolveMonitor maps a requested display index (-1 = primary) to a monitor.
func (a *Agent) resolveMonitor(idx int) proto.Monitor {
	mons := a.getMonitors(true)
	if len(mons) == 0 {
		return proto.Monitor{Index: 0, W: 1920, H: 1080, Primary: true, Adapter: -1, Output: -1}
	}
	if idx >= 0 && idx < len(mons) {
		return mons[idx]
	}
	for _, m := range mons {
		if m.Primary {
			return m
		}
	}
	return mons[0]
}

func (a *Agent) hello() map[string]any {
	host, _ := os.Hostname()
	a.encMu.Lock()
	encs := append([]string(nil), a.encoders...)
	a.encMu.Unlock()
	// shortcut: devices are listed once per agent start; a cable added later shows after a restart
	a.audioOnce.Do(func() { a.audioDevs = listAudioDevices(a.ffmpeg) })
	return map[string]any{
		"type": "hello", "proto": proto.Version, "id": a.cfg.ID, "name": a.cfg.Name,
		"version": version, "os": runtime.GOOS, "hostname": host, "monitors": a.getMonitors(true),
		"encoders": encs, "ffmpeg": a.ffmpeg != "", "viewOnly": a.cfg.ViewOnly, "capture": a.cfg.Capture,
		"audio": a.audioDevs,
	}
}

func (a *Agent) run() {
	backoff := time.Second
	for {
		started := time.Now()
		err := a.connectOnce()
		a.streamer.Stop()
		a.audio.Start("")
		a.input.ReleaseAll()
		if time.Since(started) > time.Minute {
			backoff = time.Second
		}
		wait := backoff + time.Duration(rand.Int63n(int64(backoff/2)+1))
		log.Printf("disconnected: %v (retrying in %v)", err, wait.Round(100*time.Millisecond))
		time.Sleep(wait)
		if backoff < 30*time.Second {
			backoff *= 2
		}
	}
}

func (a *Agent) connectOnce() error {
	token, err := readToken(a.cfg.TokenFile)
	if err != nil {
		return fmt.Errorf("token file %s: %w", a.cfg.TokenFile, err)
	}
	u := a.cfg.Server + "/ws/agent?id=" + url.QueryEscape(a.cfg.ID)
	hdr := http.Header{}
	hdr.Set("Authorization", "Bearer "+token)
	hdr.Set("User-Agent", "remoteplus-agent/"+version)
	c, err := ws.Dial(context.Background(), u, ws.DialOptions{Header: hdr, TLSConfig: &tls.Config{InsecureSkipVerify: a.cfg.Insecure}})
	if err != nil {
		return err
	}
	c.SetReadLimit(1 << 20)
	s := &session{c: c, send: make(chan outMsg, 96), done: make(chan struct{})}
	s.needKey.Store(true)
	c.SetPingHandler(func() { c.SetReadDeadline(time.Now().Add(90 * time.Second)) })
	go s.writer()
	a.sess.Store(s)
	defer func() {
		a.sess.CompareAndSwap(s, nil)
		s.close()
		a.setViewers(nil)
	}()
	log.Printf("connected to %s", a.cfg.Server)
	s.sendJSON(a.hello())
	go a.statusLoop(s)
	for {
		c.SetReadDeadline(time.Now().Add(90 * time.Second))
		op, data, err := c.ReadMessage()
		if err != nil {
			return err
		}
		if op == ws.OpText {
			a.handle(s, data)
		}
	}
}

func (a *Agent) handle(s *session, data []byte) {
	var c proto.Control
	if json.Unmarshal(data, &c) != nil {
		return
	}
	switch c.Type {
	case "start":
		if a.ffmpeg == "" {
			s.sendJSON(proto.StreamState{Type: "stream", State: "error", Monitor: c.Monitor, Quality: c.Quality,
				Error: "ffmpeg is not installed on this machine"})
			return
		}
		s.needKey.Store(true)
		log.Printf("stream requested: display %d, quality %s", c.Monitor, c.Quality)
		a.streamer.Start(StreamParams{Monitor: c.Monitor, Quality: c.Quality})
	case "stop":
		log.Printf("stream stopped (no viewers)")
		a.streamer.Stop()
		s.sendJSON(proto.StreamState{Type: "stream", State: "stopped"})
	case "input":
		if a.cfg.ViewOnly {
			return
		}
		mon := a.streamer.CurrentMonitor()
		if mon.W == 0 {
			mon = a.resolveMonitor(-1)
		}
		for _, e := range c.Events {
			a.input.Handle(e, mon)
		}
	case "ping":
		s.sendJSON(map[string]any{"type": "pong", "t": c.T, "v": c.V})
	case "audio":
		log.Printf("audio requested: %q", c.V)
		a.audio.Start(c.V)
	case "viewers":
		var m struct {
			List []viewerInfo `json:"list"`
		}
		if json.Unmarshal(data, &m) == nil {
			a.setViewers(m.List)
		}
	}
}

func (a *Agent) setViewers(v []viewerInfo) {
	a.viewMu.Lock()
	a.viewers = v
	a.viewMu.Unlock()
	ctl := false
	for _, x := range v {
		ctl = ctl || x.Control
	}
	a.streamer.SetControlled(ctl)
}

// serveStatus answers GET http://127.0.0.1:<port>/ (any path) with
// {"connected":true,"viewers":["Liam"],"control":false,...} for Sentry+.
func (a *Agent) serveStatus(port int) {
	addr := fmt.Sprintf("127.0.0.1:%d", port)
	h := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		host := r.Host
		if hh, _, err := net.SplitHostPort(r.Host); err == nil {
			host = hh
		}
		if host != "127.0.0.1" && host != "localhost" { // blocks DNS-rebinding reads from web pages
			http.Error(w, "forbidden", http.StatusForbidden)
			return
		}
		a.viewMu.Lock()
		names, controlBy := []string{}, []string{}
		for _, v := range a.viewers {
			names = append(names, v.User)
			if v.Control {
				controlBy = append(controlBy, v.User)
			}
		}
		a.viewMu.Unlock()
		mon := a.streamer.CurrentMonitor()
		w.Header().Set("Content-Type", "application/json")
		w.Header().Set("Cache-Control", "no-store")
		json.NewEncoder(w).Encode(map[string]any{
			"connected": a.sess.Load() != nil, "viewers": names, "control": len(controlBy) > 0, "controlBy": controlBy,
			"streaming": mon.W > 0, "machine": a.cfg.Name, "version": version,
		})
	})
	srv := &http.Server{Addr: addr, Handler: h, ReadHeaderTimeout: 5 * time.Second}
	if err := srv.ListenAndServe(); err != nil {
		log.Printf("status endpoint %s unavailable: %v", addr, err)
	}
}

func (a *Agent) sendStream(st proto.StreamState) {
	st.Type = "stream"
	if s := a.sess.Load(); s != nil {
		s.sendJSON(st)
	}
}

// emitVideo queues a frame; on a full queue it drops frames until the next
// keyframe so latency never builds up on a slow venue uplink.
func (a *Agent) emitVideo(pkt []byte, key bool) {
	s := a.sess.Load()
	if s == nil {
		return
	}
	if s.needKey.Load() && !key {
		return
	}
	if s.trySend(outMsg{bin: true, data: pkt}) {
		if key {
			s.needKey.Store(false)
		}
	} else {
		s.needKey.Store(true)
		a.drops.Add(1)
	}
}

func (a *Agent) statusLoop(s *session) {
	t := time.NewTicker(2 * time.Second)
	defer t.Stop()
	for {
		a.sendStatus(s)
		select {
		case <-s.done:
			return
		case <-t.C:
		}
	}
}
