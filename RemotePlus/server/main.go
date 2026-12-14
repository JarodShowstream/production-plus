// Remote+ server: runs on the shop PC. Serves the dashboard and
// viewer, authenticates people, and relays video/input between browsers and
// the agents on the show machines.
package main

import (
	"bytes"
	"crypto/subtle"
	"crypto/tls"
	"embed"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"io/fs"
	"log"
	"net"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"sync"
	"time"

	"showstream/remote/internal/ws"
)

var version = "0.3.0"

//go:embed web
var webEmbed embed.FS

// Config is server.json.
type Config struct {
	Listen       string `json:"listen"`                 // e.g. "127.0.0.1:8080" behind Caddy, ":443" with tlsCert
	TLSCert      string `json:"tlsCert,omitempty"`      // PEM cert (reloaded automatically when the file changes)
	TLSKey       string `json:"tlsKey,omitempty"`       // PEM key
	BehindProxy  bool   `json:"behindProxy"`            // trust X-Forwarded-For / CF-Connecting-IP, Secure cookies
	AgentToken   string `json:"agentToken"`             // shared secret the agents present
	SessionHours int    `json:"sessionHours,omitempty"` // login lifetime (default 24)
	DataDir      string `json:"dataDir,omitempty"`      // machines.json + audit.log (default: next to server.json)
	Pin          string `json:"pin,omitempty"`          // hashed shared team PIN (set with: RemotePlusServer pin 1234)
	Users        []User `json:"users,omitempty"`        // optional personal accounts
}

func exeDir() string {
	p, err := os.Executable()
	if err != nil {
		return "."
	}
	return filepath.Dir(p)
}

func loadConfig(path string) (*Config, error) {
	b, err := os.ReadFile(path)
	if err != nil {
		return nil, err
	}
	b = bytes.TrimPrefix(b, []byte("\xef\xbb\xbf")) // UTF-8 BOM from Notepad/PowerShell
	var c Config
	if err := json.Unmarshal(b, &c); err != nil {
		return nil, fmt.Errorf("%s: %w", path, err)
	}
	if c.Listen == "" {
		c.Listen = "127.0.0.1:8080"
	}
	if c.SessionHours <= 0 {
		c.SessionHours = 24
		if c.Pin != "" {
			c.SessionHours = 24 * 30 // a phone stays signed in for 30 days
		}
	}
	if c.DataDir == "" {
		c.DataDir = filepath.Dir(path)
	}
	if len(c.AgentToken) < 16 {
		return nil, errors.New("agentToken missing or too short (run: RemotePlusServer token)")
	}
	if len(c.Users) == 0 && c.Pin == "" {
		return nil, errors.New("no PIN or users configured (run: RemotePlusServer pin 1234)")
	}
	return &c, nil
}

func saveConfig(path string, c *Config) error {
	b, err := json.MarshalIndent(c, "", "  ")
	if err != nil {
		return err
	}
	return writeFileAtomic(path, b, 0o600)
}

func usage() {
	fmt.Print(`Remote+ server ` + version + `

Usage:
  RemotePlusServer [-config server.json]     run the server
  RemotePlusServer init [-pin 1234] [-plain] first-time setup (writes server.json)
  RemotePlusServer pin <digits>              change the team PIN (6-12 digits)
  RemotePlusServer rotate-token              issue a new agent token
  RemotePlusServer user <name> [-totp] [-view] [-delete] [-config ...]
                                       add a user / reset password / toggle 2FA
  RemotePlusServer token                     print a new random agent token
  RemotePlusServer version
`)
}

func main() {
	log.SetFlags(log.LstdFlags)
	defCfg := filepath.Join(exeDir(), "server.json")
	if len(os.Args) > 1 {
		switch os.Args[1] {
		case "init":
			cmdInit(os.Args[2:], defCfg)
			return
		case "user":
			cmdUser(os.Args[2:], defCfg)
			return
		case "pin":
			cmdPin(os.Args[2:], defCfg)
			return
		case "rotate-token":
			cmdRotateToken(os.Args[2:], defCfg)
			return
		case "token":
			fmt.Println(randToken(32))
			return
		case "version", "-version", "--version":
			fmt.Println(version)
			return
		case "help", "-h", "-help", "--help":
			usage()
			return
		}
	}
	fset := flag.NewFlagSet("RemotePlusServer", flag.ExitOnError)
	cfgPath := fset.String("config", defCfg, "config file")
	fset.Parse(os.Args[1:])
	cfg, err := loadConfig(*cfgPath)
	if err != nil {
		if errors.Is(err, os.ErrNotExist) {
			log.Fatalf("no config at %s - run `RemotePlusServer init` first", *cfgPath)
		}
		log.Fatal(err)
	}
	if err := run(cfg); err != nil {
		log.Fatal(err)
	}
}

// Server ties the pieces together.
type Server struct {
	cfg   *Config
	auth  *Auth
	hub   *Hub
	audit *Audit
	tls   bool
}

func run(cfg *Config) error {
	if err := os.MkdirAll(cfg.DataDir, 0o700); err != nil {
		return err
	}
	if lf, err := os.OpenFile(filepath.Join(cfg.DataDir, "server.log"), os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600); err == nil {
		log.SetOutput(io.MultiWriter(lf, os.Stderr)) // file first: a background task has no console
	}
	audit, err := openAudit(cfg.DataDir)
	if err != nil {
		return err
	}
	useTLS := cfg.TLSCert != "" && cfg.TLSKey != ""
	s := &Server{
		cfg:   cfg,
		auth:  newAuth(cfg.Users, cfg.Pin, time.Duration(cfg.SessionHours)*time.Hour, useTLS || cfg.BehindProxy),
		audit: audit,
		tls:   useTLS,
	}
	s.hub = newHub(audit, &Store{path: filepath.Join(cfg.DataDir, "machines.json")})

	srv := &http.Server{
		Addr:              cfg.Listen,
		Handler:           s.routes(),
		ReadHeaderTimeout: 10 * time.Second,
		IdleTimeout:       120 * time.Second,
		// HTTP/1.1 only: WebSocket upgrades need it.
		TLSNextProto: map[string]func(*http.Server, *tls.Conn, http.Handler){},
	}
	mode := "plain HTTP"
	if useTLS {
		cr := &certReloader{certPath: cfg.TLSCert, keyPath: cfg.TLSKey}
		if _, err := cr.load(); err != nil {
			return fmt.Errorf("loading certificate: %w", err)
		}
		srv.TLSConfig = &tls.Config{GetCertificate: cr.get, MinVersion: tls.VersionTLS12, NextProtos: []string{"http/1.1"}}
		mode = "HTTPS"
	} else if cfg.BehindProxy {
		mode = "plain HTTP behind an HTTPS proxy"
	}
	log.Printf("Remote+ server %s listening on %s (%s), PIN login %v, %d user(s)", version, cfg.Listen, mode, cfg.Pin != "", len(cfg.Users))
	audit.Log("-", "-", "server-start", version)
	if useTLS {
		return srv.ListenAndServeTLS("", "")
	}
	return srv.ListenAndServe()
}

func (s *Server) routes() http.Handler {
	mux := http.NewServeMux()
	web, _ := fs.Sub(webEmbed, "web")
	static := http.FileServerFS(web)

	mux.HandleFunc("GET /", func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/", "/index.html", "/view.html":
			if s.auth.SessionFrom(r) == nil {
				http.Redirect(w, r, "/login.html?next="+url.QueryEscape(r.URL.RequestURI()), http.StatusFound)
				return
			}
		}
		w.Header().Set("Cache-Control", "no-cache")
		static.ServeHTTP(w, r)
	})
	// Short link to one machine, e.g. /m/TUF3 (for Sentry+'s "Screen" button).
	mux.HandleFunc("GET /m/{id}", func(w http.ResponseWriter, r *http.Request) {
		http.Redirect(w, r, "/view.html?id="+url.QueryEscape(sanitizeID(r.PathValue("id"))), http.StatusFound)
	})
	mux.HandleFunc("GET /healthz", func(w http.ResponseWriter, r *http.Request) { w.Write([]byte("ok\n")) })
	mux.HandleFunc("POST /api/login", s.handleLogin)
	mux.HandleFunc("GET /api/authmode", func(w http.ResponseWriter, r *http.Request) {
		writeJSON(w, 200, map[string]any{"pin": s.cfg.Pin != "", "users": len(s.cfg.Users) > 0})
	})
	mux.HandleFunc("POST /api/logout", s.handleLogout)
	mux.HandleFunc("GET /api/me", s.withSession(func(w http.ResponseWriter, r *http.Request, sess *Session) {
		writeJSON(w, 200, map[string]any{"user": sess.User, "role": sess.Role, "version": version})
	}))
	mux.HandleFunc("GET /api/machines", s.withSession(func(w http.ResponseWriter, r *http.Request, sess *Session) {
		writeJSON(w, 200, map[string]any{"machines": s.hub.snapshot(sess.Role == "admin"), "now": time.Now()})
	}))
	mux.HandleFunc("DELETE /api/machines/{id}", s.withSession(func(w http.ResponseWriter, r *http.Request, sess *Session) {
		if sess.Role != "admin" || !strictOrigin(r) {
			writeJSON(w, 403, map[string]any{"error": "forbidden"})
			return
		}
		id := sanitizeID(r.PathValue("id"))
		if err := s.hub.forget(id); err != nil {
			writeJSON(w, 409, map[string]any{"error": err.Error()})
			return
		}
		s.audit.Log(sess.User, s.clientIP(r), "forget", id)
		writeJSON(w, 200, map[string]any{"ok": true})
	}))
	mux.HandleFunc("GET /ws/agent", s.handleAgent)
	mux.HandleFunc("GET /ws/view", s.handleView)
	return s.securityHeaders(mux)
}

func (s *Server) securityHeaders(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		h := w.Header()
		h.Set("Content-Security-Policy", "default-src 'self'; connect-src 'self' ws: wss:; img-src 'self' data: blob:; "+
			"style-src 'self'; script-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'")
		h.Set("X-Content-Type-Options", "nosniff")
		h.Set("X-Frame-Options", "DENY")
		h.Set("Referrer-Policy", "no-referrer")
		h.Set("Permissions-Policy", "camera=(), microphone=(), geolocation=()")
		if s.tls || s.cfg.BehindProxy {
			h.Set("Strict-Transport-Security", "max-age=31536000")
		}
		next.ServeHTTP(w, r)
	})
}

func (s *Server) withSession(fn func(http.ResponseWriter, *http.Request, *Session)) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		sess := s.auth.SessionFrom(r)
		if sess == nil {
			writeJSON(w, 401, map[string]any{"error": "not signed in"})
			return
		}
		fn(w, r, sess)
	}
}

func (s *Server) handleLogin(w http.ResponseWriter, r *http.Request) {
	if !strictOrigin(r) {
		writeJSON(w, 403, map[string]any{"error": "bad origin"})
		return
	}
	var in struct{ User, Pass, Code, Pin, Name string }
	if err := json.NewDecoder(http.MaxBytesReader(w, r.Body, 4096)).Decode(&in); err != nil {
		writeJSON(w, 400, map[string]any{"error": "bad request"})
		return
	}
	ip := s.clientIP(r)
	var sess *Session
	var err error
	if in.Pin != "" {
		sess, err = s.auth.LoginPIN(in.Pin, in.Name, ip)
	} else {
		sess, err = s.auth.Login(in.User, in.Pass, in.Code, ip)
	}
	if err != nil {
		s.audit.Log(clip(in.User+in.Name, 64), ip, "login-fail", err.Error())
		writeJSON(w, 401, map[string]any{"error": err.Error()})
		return
	}
	s.auth.setCookie(w, sess)
	s.audit.Log(sess.User, ip, "login", "")
	writeJSON(w, 200, map[string]any{"ok": true, "user": sess.User, "role": sess.Role})
}

func (s *Server) handleLogout(w http.ResponseWriter, r *http.Request) {
	if c, err := r.Cookie(sessionCookie); err == nil {
		if sess := s.auth.SessionFrom(r); sess != nil {
			s.audit.Log(sess.User, s.clientIP(r), "logout", "")
		}
		s.auth.Logout(c.Value)
	}
	s.auth.clearCookie(w)
	writeJSON(w, 200, map[string]any{"ok": true})
}

func (s *Server) handleAgent(w http.ResponseWriter, r *http.Request) {
	ip := s.clientIP(r)
	tok := strings.TrimPrefix(r.Header.Get("Authorization"), "Bearer ")
	if subtle.ConstantTimeCompare([]byte(tok), []byte(s.cfg.AgentToken)) != 1 {
		s.audit.Log("-", ip, "agent-auth-fail", clip(r.URL.Query().Get("id"), 64))
		http.Error(w, "unauthorized", http.StatusUnauthorized)
		return
	}
	id := sanitizeID(r.URL.Query().Get("id"))
	if id == "" {
		http.Error(w, "missing id", http.StatusBadRequest)
		return
	}
	c, err := ws.Upgrade(w, r, func(*http.Request) bool { return true })
	if err != nil {
		return
	}
	c.SetReadLimit(16 << 20)
	p := newPeer(c, 1024)
	m := s.hub.agentUp(id, p, ip)
	defer func() {
		p.close()
		s.hub.agentDown(m, p)
	}()
	for {
		c.SetReadDeadline(time.Now().Add(75 * time.Second))
		op, data, err := c.ReadMessage()
		if err != nil {
			return
		}
		if op == ws.OpBinary {
			s.hub.agentVideo(m, p, data)
		} else {
			s.hub.agentText(m, p, data)
		}
	}
}

func (s *Server) handleView(w http.ResponseWriter, r *http.Request) {
	sess := s.auth.SessionFrom(r)
	if sess == nil {
		http.Error(w, "not signed in", http.StatusUnauthorized)
		return
	}
	id := sanitizeID(r.URL.Query().Get("id"))
	c, err := ws.Upgrade(w, r, strictOrigin)
	if err != nil {
		return
	}
	c.SetReadLimit(64 << 10)
	v := &Viewer{id: randToken(9), user: sess.User, role: sess.Role, ip: s.clientIP(r), peer: newPeer(c, 192)}
	if !s.hub.viewerJoin(id, v) {
		v.peer.sendJSON(map[string]any{"type": "error", "error": "Unknown machine"})
		time.Sleep(200 * time.Millisecond)
		v.peer.close()
		return
	}
	defer func() {
		v.peer.close()
		s.hub.viewerLeave(v)
	}()
	lastCheck := time.Now()
	for {
		c.SetReadDeadline(time.Now().Add(75 * time.Second))
		op, data, err := c.ReadMessage()
		if err != nil {
			return
		}
		if time.Since(lastCheck) > 30*time.Second { // logged out or expired: drop the socket
			lastCheck = time.Now()
			if !s.auth.Valid(sess.Token) {
				return
			}
		}
		if op == ws.OpText {
			s.hub.viewerText(v, data)
		}
	}
}

// Valid reports whether a session token is still live.
func (a *Auth) Valid(token string) bool {
	a.mu.Lock()
	defer a.mu.Unlock()
	sess := a.sessions[token]
	return sess != nil && time.Now().Before(sess.Expires)
}

func (s *Server) clientIP(r *http.Request) string {
	if s.cfg.BehindProxy {
		if v := strings.TrimSpace(r.Header.Get("CF-Connecting-IP")); v != "" {
			return v
		}
		if xff := r.Header.Get("X-Forwarded-For"); xff != "" {
			parts := strings.Split(xff, ",")
			return strings.TrimSpace(parts[len(parts)-1])
		}
	}
	host, _, err := net.SplitHostPort(r.RemoteAddr)
	if err != nil {
		return r.RemoteAddr
	}
	return host
}

// strictOrigin requires a browser Origin header matching the host (CSRF guard
// for cookie-authenticated endpoints).
func strictOrigin(r *http.Request) bool {
	return r.Header.Get("Origin") != "" && ws.SameOrigin(r)
}

var idRe = regexp.MustCompile(`[^a-z0-9._-]`)

func sanitizeID(s string) string {
	s = idRe.ReplaceAllString(strings.ToLower(strings.TrimSpace(s)), "")
	if len(s) > 64 {
		s = s[:64]
	}
	return s
}

func writeJSON(w http.ResponseWriter, code int, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(code)
	json.NewEncoder(w).Encode(v)
}

// certReloader serves a PEM cert/key pair and reloads it when the files change
// (e.g. after win-acme renews it).
type certReloader struct {
	certPath, keyPath string
	mu                sync.Mutex
	cert              *tls.Certificate
	mod               time.Time
	checked           time.Time
}

func (c *certReloader) load() (*tls.Certificate, error) {
	st, err := os.Stat(c.certPath)
	if err != nil {
		return nil, err
	}
	if c.cert != nil && !st.ModTime().After(c.mod) {
		return c.cert, nil
	}
	cert, err := tls.LoadX509KeyPair(c.certPath, c.keyPath)
	if err != nil {
		return nil, err
	}
	c.cert, c.mod = &cert, st.ModTime()
	return c.cert, nil
}

func (c *certReloader) get(*tls.ClientHelloInfo) (*tls.Certificate, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.cert != nil && time.Since(c.checked) < time.Minute {
		return c.cert, nil
	}
	c.checked = time.Now()
	cert, err := c.load()
	if err != nil && c.cert != nil {
		log.Printf("certificate reload failed, keeping old one: %v", err)
		return c.cert, nil
	}
	return cert, err
}
