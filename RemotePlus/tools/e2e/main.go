// e2e drives a running server + agent like a browser would and checks the
// whole path: login, dashboard, video relay, switching, catch-up, input,
// permissions. Usage: go run ./tools/e2e -base http://127.0.0.1:18080
package main

import (
	"bytes"
	"context"
	"crypto/hmac"
	"crypto/sha1"
	"encoding/base32"
	"encoding/binary"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"net/http"
	"net/http/cookiejar"
	"os"
	"strings"
	"time"

	"showstream/remote/internal/ws"
)

var base = flag.String("base", "http://127.0.0.1:18080", "server URL")
var totpFile = flag.String("totp", "/home/claude/e2e/totp.txt", "jarod's TOTP secret")
var pin = flag.String("pin", os.Getenv("SSR_TEST_PIN"), "team PIN configured on the test server")
var out = flag.String("out", "/home/claude/e2e/capture.h264", "where to write received video")

var failures int

func check(ok bool, format string, a ...any) {
	status := "PASS"
	if !ok {
		status = "FAIL"
		failures++
	}
	fmt.Printf("[%s] %s\n", status, fmt.Sprintf(format, a...))
}

type client struct {
	hc *http.Client
}

func newClient() *client {
	jar, _ := cookiejar.New(nil)
	return &client{hc: &http.Client{Jar: jar, Timeout: 10 * time.Second}}
}

func (c *client) post(path string, body any, origin bool) (int, map[string]any) {
	b, _ := json.Marshal(body)
	req, _ := http.NewRequest("POST", *base+path, bytes.NewReader(b))
	req.Header.Set("Content-Type", "application/json")
	if origin {
		req.Header.Set("Origin", *base)
	}
	resp, err := c.hc.Do(req)
	if err != nil {
		return 0, nil
	}
	defer resp.Body.Close()
	var m map[string]any
	json.NewDecoder(resp.Body).Decode(&m)
	return resp.StatusCode, m
}

func (c *client) get(path string) (int, []byte) {
	resp, err := c.hc.Get(*base + path)
	if err != nil {
		return 0, nil
	}
	defer resp.Body.Close()
	b, _ := io.ReadAll(resp.Body)
	return resp.StatusCode, b
}

func (c *client) dial(id string) (*ws.Conn, error) {
	h := http.Header{}
	h.Set("Origin", *base)
	req, _ := http.NewRequest("GET", *base, nil)
	var cookies []string
	for _, ck := range c.hc.Jar.Cookies(req.URL) {
		cookies = append(cookies, ck.Name+"="+ck.Value)
	}
	h.Set("Cookie", strings.Join(cookies, "; "))
	return ws.Dial(context.Background(), "ws"+strings.TrimPrefix(*base, "http")+"/ws/view?id="+id, ws.DialOptions{Header: h})
}

func totpNow(secret string) string {
	key, _ := base32.StdEncoding.WithPadding(base32.NoPadding).DecodeString(strings.TrimSpace(secret))
	var msg [8]byte
	binary.BigEndian.PutUint64(msg[:], uint64(time.Now().Unix()/30))
	m := hmac.New(sha1.New, key)
	m.Write(msg[:])
	s := m.Sum(nil)
	o := s[len(s)-1] & 0x0f
	v := (uint32(s[o])&0x7f)<<24 | uint32(s[o+1])<<16 | uint32(s[o+2])<<8 | uint32(s[o+3])
	return fmt.Sprintf("%06d", v%1000000)
}

type viewer struct {
	c        *ws.Conn
	texts    []map[string]any
	packets  [][]byte
	firstKey bool
	started  bool     // saw a "stream started" message during this collect
	post     [][]byte // packets that arrived after it
}

// collect reads for d, gathering JSON and video packets.
func (v *viewer) collect(d time.Duration) {
	deadline := time.Now().Add(d)
	for time.Now().Before(deadline) {
		v.c.SetReadDeadline(deadline)
		op, data, err := v.c.ReadMessage()
		if err != nil {
			return
		}
		if op == ws.OpText {
			var m map[string]any
			json.Unmarshal(data, &m)
			v.texts = append(v.texts, m)
			if s, ok := m["stream"].(map[string]any); ok && s["state"] == "started" {
				v.started, v.post = true, nil
			}
		} else {
			if len(v.packets) == 0 {
				v.firstKey = data[1]&1 == 1
			}
			v.packets = append(v.packets, data)
			if v.started {
				v.post = append(v.post, data)
			}
		}
	}
}

func (v *viewer) find(typ string) []map[string]any {
	var out []map[string]any
	for _, m := range v.texts {
		if m["type"] == typ {
			out = append(out, m)
		}
	}
	return out
}

func (v *viewer) send(m any) {
	b, _ := json.Marshal(m)
	v.c.WriteMessage(ws.OpText, b)
}

func streamStarted(v *viewer) map[string]any {
	for _, m := range v.find("stream") {
		if s, ok := m["stream"].(map[string]any); ok && s["state"] == "started" {
			return s
		}
	}
	return nil
}

func main() {
	flag.Parse()

	// --- auth ---
	anon := newClient()
	code, _ := anon.get("/api/machines")
	check(code == 401, "machines API needs login (got %d)", code)
	resp, _ := anon.hc.Get(*base + "/")
	check(resp != nil && strings.HasSuffix(resp.Request.URL.Path, "/login.html"), "dashboard redirects to login")
	code, _ = anon.post("/api/login", map[string]string{"user": "join", "pass": "showstream-test-1"}, false)
	check(code == 403, "login without Origin header is refused (CSRF guard) (got %d)", code)
	code, _ = anon.post("/api/login", map[string]string{"user": "join", "pass": "wrong-password"}, true)
	check(code == 401, "wrong password refused (got %d)", code)

	jarod := newClient()
	code, _ = jarod.post("/api/login", map[string]string{"user": "jarod", "pass": "showstream-test-2"}, true)
	check(code == 401, "2FA user without code refused (got %d)", code)
	secret, _ := os.ReadFile(*totpFile)
	code, _ = jarod.post("/api/login", map[string]string{"user": "jarod", "pass": "showstream-test-2", "code": totpNow(string(secret))}, true)
	check(code == 200, "2FA user with correct code accepted (got %d)", code)

	join := newClient()
	code, m := join.post("/api/login", map[string]string{"user": "JOIN", "pass": "showstream-test-1"}, true)
	check(code == 200 && m["role"] == "admin", "join logs in (case-insensitive user) as admin (got %d %v)", code, m)

	// --- team PIN ---
	liam := newClient()
	code, _ = liam.post("/api/login", map[string]string{"pin": "000000", "name": "Liam"}, true)
	check(code == 401, "wrong PIN refused (got %d)", code)
	code, m = liam.post("/api/login", map[string]string{"pin": *pin, "name": "Liam"}, true)
	check(code == 200 && m["user"] == "Liam", "team PIN signs in as Liam (got %d %v)", code, m)
	code, _ = liam.get("/api/machines")
	check(code == 200, "PIN session can see machines")

	// --- short link ---
	noRedir := &http.Client{Jar: join.hc.Jar, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	if resp, err := noRedir.Get(*base + "/m/TUF7"); err == nil {
		check(resp.StatusCode == 302 && resp.Header.Get("Location") == "/view.html?id=tuf7", "/m/TUF7 opens the viewer (%d %s)", resp.StatusCode, resp.Header.Get("Location"))
		resp.Body.Close()
	}
	anonNR := &http.Client{CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	if resp, err := anonNR.Get(*base + "/view.html?id=tuf7"); err == nil {
		check(strings.HasPrefix(resp.Header.Get("Location"), "/login.html?next=%2Fview.html"), "signed-out deep link returns there after PIN (%s)", resp.Header.Get("Location"))
		resp.Body.Close()
	}

	// --- dashboard ---
	var list struct {
		Machines []struct {
			ID      string         `json:"id"`
			Online  bool           `json:"online"`
			Group   string         `json:"group"`
			Status  map[string]any `json:"status"`
			Viewers []any          `json:"viewers"`
		} `json:"machines"`
	}
	for i := 0; i < 20; i++ {
		_, body := join.get("/api/machines")
		json.Unmarshal(body, &list)
		if len(list.Machines) > 0 && list.Machines[0].Online && list.Machines[0].Status != nil {
			break
		}
		time.Sleep(500 * time.Millisecond)
	}
	check(len(list.Machines) == 1 && list.Machines[0].ID == "tuf7" && list.Machines[0].Online, "agent tuf7 is online on the dashboard")
	if len(list.Machines) > 0 && list.Machines[0].Status != nil {
		vm, _ := list.Machines[0].Status["vmix"].(map[string]any)
		check(vm != nil && vm["preset"] == "Gala Night 2026" && vm["recording"] == true && vm["streaming"] == true &&
			vm["fullscreen"] == true && vm["active"] == "Cam 1 - Wide", "vMix status parsed (preset/active/flags): %v", vm)
		mons, _ := list.Machines[0].Status["monitors"].([]any)
		check(len(mons) == 2, "two displays reported (%d)", len(mons))
	}

	// --- viewer 1: start stream on primary ---
	c1, err := join.dial("tuf7")
	check(err == nil, "viewer websocket opens (%v)", err)
	if err != nil {
		os.Exit(1)
	}
	v1 := &viewer{c: c1}
	v1.send(map[string]any{"type": "start", "monitor": -1, "quality": "med", "join": true})
	t0 := time.Now()
	v1.collect(4 * time.Second)
	info := v1.find("info")
	check(len(info) == 1 && info[0]["user"] == "join", "info message received")
	st := streamStarted(v1)
	check(st != nil && st["width"] == 1280.0 && st["height"] == 720.0 && st["monitor"] == 0.0,
		"stream started on display 1 at 1280x720 (med): %v", st)
	check(len(v1.packets) > 40 && v1.firstKey, "video flowing: %d packets in 4s, first is keyframe=%v", len(v1.packets), v1.firstKey)
	_ = t0

	// write received video for ffprobe
	var buf bytes.Buffer
	for _, p := range v1.packets {
		buf.Write(p[10:])
	}
	os.WriteFile(*out, buf.Bytes(), 0o644)

	// --- viewer 2 (jarod) joins: must get catch-up (keyframe) immediately, not switch the stream ---
	c2, err := jarod.dial("tuf7")
	check(err == nil, "second viewer opens")
	v2 := &viewer{c: c2}
	v2.send(map[string]any{"type": "start", "monitor": 1, "quality": "low", "join": true})
	start2 := time.Now()
	v2.collect(1500 * time.Millisecond)
	check(len(v2.packets) > 5 && v2.firstKey, "joining viewer got cached GOP immediately (%d packets in %v, first key=%v)",
		len(v2.packets), time.Since(start2).Round(time.Millisecond), v2.firstKey)
	check(len(v2.find("switch")) == 0, "joining with join=true did not switch the stream")
	vl := v2.find("viewers")
	check(len(vl) > 0, "viewer list broadcast")

	// --- input: view-only by default ---
	v1.send(map[string]any{"type": "input", "e": []map[string]any{{"t": "md", "b": 0}}})
	v1.send(map[string]any{"type": "control", "on": true})
	v1.collect(500 * time.Millisecond)
	ctl := v1.find("control")
	check(len(ctl) > 0 && ctl[len(ctl)-1]["on"] == true, "take control acknowledged")
	time.Sleep(300 * time.Millisecond)
	if resp, err := http.Get("http://127.0.0.1:47215/"); err == nil {
		var st map[string]any
		json.NewDecoder(resp.Body).Decode(&st)
		resp.Body.Close()
		check(st["connected"] == true && st["control"] == true && fmt.Sprint(st["viewers"]) == "[jarod join]",
			"agent status endpoint shows viewers and control: %v", st)
	} else {
		check(false, "agent status endpoint reachable: %v", err)
	}
	req0, _ := http.NewRequest("GET", "http://127.0.0.1:47215/", nil)
	req0.Host = "evil.example"
	if resp, err := http.DefaultClient.Do(req0); err == nil {
		check(resp.StatusCode == 403, "status endpoint refuses foreign Host header (DNS rebinding) (%d)", resp.StatusCode)
		resp.Body.Close()
	}
	v1.send(map[string]any{"type": "input", "e": []map[string]any{
		{"t": "mm", "x": 0.5, "y": 0.25}, {"t": "md", "b": 0}, {"t": "mu", "b": 0},
		{"t": "kd", "c": "ControlLeft"}, {"t": "kd", "c": "KeyS"}, {"t": "ku", "c": "KeyS"}, {"t": "ku", "c": "ControlLeft"},
		{"t": "tx", "s": "Hello ✓"}, {"t": "wh", "d": -240}, {"t": "bogus"}, {"t": "mm", "x": 7, "y": -3},
	}})

	// --- ping/pong through the agent ---
	v1.send(map[string]any{"type": "ping", "t": 12345.5})
	v1.texts = nil
	v1.collect(800 * time.Millisecond)
	pongs := v1.find("pong")
	check(len(pongs) > 0 && pongs[0]["t"] == 12345.5, "ping round-trips through the agent")

	// --- view-only account cannot control ---
	client := newClient()
	client.post("/api/login", map[string]string{"user": "client", "pass": "showstream-test-3"}, true)
	c3, _ := client.dial("tuf7")
	v3 := &viewer{c: c3}
	v3.send(map[string]any{"type": "start", "monitor": -1, "quality": "med", "join": true})
	v3.send(map[string]any{"type": "control", "on": true})
	v3.collect(800 * time.Millisecond)
	ctl3 := v3.find("control")
	check(len(ctl3) > 0 && ctl3[len(ctl3)-1]["on"] == false && len(v3.find("error")) > 0, "view-only account refused control")
	v3.send(map[string]any{"type": "input", "e": []map[string]any{{"t": "tx", "s": "SHOULD-NOT-ARRIVE"}}})
	c3.Close()

	// --- switch display + quality (explicit) ---
	v1.texts, v1.packets, v1.started, v1.post = nil, nil, false, nil
	v1.send(map[string]any{"type": "start", "monitor": 1, "quality": "low", "join": false})
	v1.collect(4 * time.Second)
	st = streamStarted(v1)
	check(st != nil && st["monitor"] == 1.0 && st["width"] == 960.0 && st["height"] == 540.0,
		"switched to display 2 at low (960x540): %v", st)
	check(len(v1.find("switch")) > 0, "switch announced to viewers")
	check(len(v1.post) > 20 && v1.post[0][1]&1 == 1, "new stream starts with a keyframe after the switch (%d packets)", len(v1.post))
	v2.texts = nil
	v2.collect(300 * time.Millisecond)

	// --- foreign origin is refused on the viewer socket ---
	h := http.Header{}
	h.Set("Origin", "https://evil.example")
	req, _ := http.NewRequest("GET", *base, nil)
	for _, ck := range join.hc.Jar.Cookies(req.URL) {
		h.Set("Cookie", ck.Name+"="+ck.Value)
	}
	_, err = ws.Dial(context.Background(), "ws"+strings.TrimPrefix(*base, "http")+"/ws/view?id=tuf-7", ws.DialOptions{Header: h})
	check(err != nil, "cross-site websocket refused (%v)", err)

	// --- agent token required ---
	h2 := http.Header{}
	h2.Set("Authorization", "Bearer wrong")
	_, err = ws.Dial(context.Background(), "ws"+strings.TrimPrefix(*base, "http")+"/ws/agent?id=evil", ws.DialOptions{Header: h2})
	check(err != nil, "agent with wrong token refused (%v)", err)

	// --- leave: stream stops after grace period ---
	c1.Close()
	c2.Close()
	time.Sleep(10 * time.Second)
	_, body := join.get("/api/machines")
	json.Unmarshal(body, &list)
	check(len(list.Machines) == 1 && len(list.Machines[0].Viewers) == 0, "no viewers after leaving")

	// --- PIN lockout: 5 wrong tries from one IP blocks even the right PIN ---
	bad := newClient()
	for i := 0; i < 5; i++ {
		bad.post("/api/login", map[string]string{"pin": fmt.Sprintf("9000%02d", i)}, true)
	}
	code, m = bad.post("/api/login", map[string]string{"pin": *pin}, true)
	check(code == 401 && strings.Contains(fmt.Sprint(m["error"]), "too many"), "PIN locked after 5 wrong tries (got %d %v)", code, m)

	// --- logout kills the session ---
	join.post("/api/logout", nil, true)
	code, _ = join.get("/api/machines")
	check(code == 401, "logged out (got %d)", code)

	fmt.Printf("\n%d failure(s)\n", failures)
	if failures > 0 {
		os.Exit(1)
	}
}
