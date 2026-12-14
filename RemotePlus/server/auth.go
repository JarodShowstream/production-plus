package main

import (
	"crypto/hmac"
	"crypto/pbkdf2"
	"crypto/rand"
	"crypto/sha1"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base32"
	"encoding/base64"
	"encoding/binary"
	"errors"
	"fmt"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"time"
)

const (
	pbkdf2Iter    = 600000
	sessionCookie = "ssr_session"
	failWindow    = 15 * time.Minute
	maxFails      = 8
)

// User is a login account stored in server.json.
type User struct {
	Name string `json:"name"`
	Hash string `json:"hash"`
	TOTP string `json:"totp,omitempty"` // base32 secret; empty = 2FA off
	Role string `json:"role,omitempty"` // "admin" (default) or "view"
}

// Session is a logged-in browser.
type Session struct {
	Token   string
	User    string
	Role    string
	Expires time.Time
	PIN     bool // signed in with the shared PIN
}

type failRec struct {
	n     int
	first time.Time
}

// Auth handles passwords, 2FA, sessions and login rate limiting.
type Auth struct {
	mu       sync.Mutex
	users    map[string]User
	sessions map[string]*Session
	fails    map[string]*failRec
	lastTOTP map[string]uint64
	pinHash  string
	ttl      time.Duration
	secure   bool
}

func newAuth(users []User, pinHash string, ttl time.Duration, secureCookies bool) *Auth {
	a := &Auth{
		pinHash:  pinHash,
		users:    map[string]User{},
		sessions: map[string]*Session{},
		fails:    map[string]*failRec{},
		lastTOTP: map[string]uint64{},
		ttl:      ttl,
		secure:   secureCookies,
	}
	for _, u := range users {
		a.users[strings.ToLower(u.Name)] = u
	}
	go a.janitor()
	return a
}

func (a *Auth) janitor() {
	for range time.Tick(5 * time.Minute) {
		now := time.Now()
		a.mu.Lock()
		for k, s := range a.sessions {
			if now.After(s.Expires) {
				delete(a.sessions, k)
			}
		}
		for k, f := range a.fails {
			if now.Sub(f.first) > time.Hour {
				delete(a.fails, k)
			}
		}
		a.mu.Unlock()
	}
}

func hashPassword(pw string) (string, error) {
	salt := make([]byte, 16)
	if _, err := rand.Read(salt); err != nil {
		return "", err
	}
	key, err := pbkdf2.Key(sha256.New, pw, salt, pbkdf2Iter, 32)
	if err != nil {
		return "", err
	}
	enc := base64.RawStdEncoding
	return fmt.Sprintf("pbkdf2-sha256$%d$%s$%s", pbkdf2Iter, enc.EncodeToString(salt), enc.EncodeToString(key)), nil
}

// dummyHash keeps login timing similar for unknown users.
var dummyHash, _ = hashPassword("not-a-real-password")

func checkPassword(stored, pw string) bool {
	parts := strings.Split(stored, "$")
	if len(parts) != 4 || parts[0] != "pbkdf2-sha256" {
		return false
	}
	iter, err := strconv.Atoi(parts[1])
	if err != nil || iter < 10000 || iter > 10000000 {
		return false
	}
	enc := base64.RawStdEncoding
	salt, err1 := enc.DecodeString(parts[2])
	want, err2 := enc.DecodeString(parts[3])
	if err1 != nil || err2 != nil || len(want) == 0 {
		return false
	}
	got, err := pbkdf2.Key(sha256.New, pw, salt, iter, len(want))
	if err != nil {
		return false
	}
	return subtle.ConstantTimeCompare(got, want) == 1
}

func newTOTPSecret() string {
	b := make([]byte, 20)
	rand.Read(b)
	return base32.StdEncoding.WithPadding(base32.NoPadding).EncodeToString(b)
}

func totpURI(user, secret string) string {
	label := url.PathEscape("Remote+:" + user)
	return fmt.Sprintf("otpauth://totp/%s?secret=%s&issuer=%s&digits=6&period=30", label, secret, url.PathEscape("Remote+"))
}

func hotp(secret []byte, counter uint64) string {
	var msg [8]byte
	binary.BigEndian.PutUint64(msg[:], counter)
	m := hmac.New(sha1.New, secret)
	m.Write(msg[:])
	sum := m.Sum(nil)
	off := sum[len(sum)-1] & 0x0f
	v := (uint32(sum[off])&0x7f)<<24 | uint32(sum[off+1])<<16 | uint32(sum[off+2])<<8 | uint32(sum[off+3])
	return fmt.Sprintf("%06d", v%1000000)
}

// verifyTOTP checks a 6-digit code (±30 s) and refuses reuse. Caller holds a.mu.
func (a *Auth) verifyTOTP(u User, code string) bool {
	code = strings.TrimSpace(code)
	if len(code) != 6 {
		return false
	}
	secret, err := base32.StdEncoding.WithPadding(base32.NoPadding).DecodeString(strings.ToUpper(strings.ReplaceAll(u.TOTP, " ", "")))
	if err != nil {
		return false
	}
	now := time.Now().Unix() / 30
	for _, d := range []int64{-1, 0, 1} {
		c := uint64(now + d)
		if hmac.Equal([]byte(hotp(secret, c)), []byte(code)) {
			key := strings.ToLower(u.Name)
			if c <= a.lastTOTP[key] {
				return false
			}
			a.lastTOTP[key] = c
			return true
		}
	}
	return false
}

// limitFor: a 4-digit PIN gets much tighter limits than passwords —
// 5 wrong tries per IP per 15 min, and 30 per hour across everyone.
func limitFor(key string) (int, time.Duration) {
	switch {
	case key == "pin:all":
		return 30, time.Hour
	case strings.HasPrefix(key, "pin:"):
		return 5, 15 * time.Minute
	}
	return maxFails, failWindow
}

func (a *Auth) blocked(keys ...string) bool {
	now := time.Now()
	for _, k := range keys {
		n, w := limitFor(k)
		if f := a.fails[k]; f != nil && now.Sub(f.first) <= w && f.n >= n {
			return true
		}
	}
	return false
}

func (a *Auth) recordFail(keys ...string) {
	now := time.Now()
	for _, k := range keys {
		_, w := limitFor(k)
		f := a.fails[k]
		if f == nil || now.Sub(f.first) > w {
			f = &failRec{first: now}
			a.fails[k] = f
		}
		f.n++
	}
}

var errLogin = errors.New("wrong user, password or code")
var errLocked = errors.New("too many failed attempts, try again in 15 minutes")

// Login verifies credentials and creates a session.
func (a *Auth) Login(name, pass, code, ip string) (*Session, error) {
	key := strings.ToLower(strings.TrimSpace(name))
	ipKey, userKey := "ip:"+ip, "user:"+key
	a.mu.Lock()
	if a.blocked(ipKey, userKey) {
		a.mu.Unlock()
		return nil, errLocked
	}
	u, ok := a.users[key]
	a.mu.Unlock()

	// Password check outside the lock: PBKDF2 is deliberately slow.
	hash := dummyHash
	if ok {
		hash = u.Hash
	}
	pwOK := checkPassword(hash, pass) && ok

	a.mu.Lock()
	defer a.mu.Unlock()
	if !pwOK || (u.TOTP != "" && !a.verifyTOTP(u, code)) {
		a.recordFail(ipKey, userKey)
		return nil, errLogin
	}
	delete(a.fails, userKey)
	role := u.Role
	if role == "" {
		role = "admin"
	}
	s := &Session{Token: randToken(32), User: u.Name, Role: role, Expires: time.Now().Add(a.ttl)}
	a.sessions[s.Token] = s
	return s, nil
}

var errPIN = errors.New("wrong PIN")
var errPINLocked = errors.New("too many wrong PINs - wait 15 minutes")

// LoginPIN signs in with the shared team PIN. name is only used to show who
// is connected and in the audit log.
func (a *Auth) LoginPIN(pin, name, ip string) (*Session, error) {
	if a.pinHash == "" {
		return nil, errPIN
	}
	keys := []string{"pin:" + ip, "pin:all"}
	a.mu.Lock()
	if a.blocked(keys...) {
		a.mu.Unlock()
		return nil, errPINLocked
	}
	a.mu.Unlock()
	ok := checkPassword(a.pinHash, strings.TrimSpace(pin))
	a.mu.Lock()
	defer a.mu.Unlock()
	if !ok {
		a.recordFail(keys...)
		return nil, errPIN
	}
	delete(a.fails, "pin:"+ip)
	name = strings.TrimSpace(name)
	if len([]rune(name)) > 24 {
		name = string([]rune(name)[:24])
	}
	if name == "" {
		name = "team"
	}
	s := &Session{Token: randToken(32), User: name, Role: "admin", Expires: time.Now().Add(a.ttl), PIN: true}
	a.sessions[s.Token] = s
	return s, nil
}

// Logout drops a session.
func (a *Auth) Logout(token string) {
	a.mu.Lock()
	delete(a.sessions, token)
	a.mu.Unlock()
}

// SessionFrom returns the request's valid session, or nil.
func (a *Auth) SessionFrom(r *http.Request) *Session {
	c, err := r.Cookie(sessionCookie)
	if err != nil || c.Value == "" {
		return nil
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	s := a.sessions[c.Value]
	if s == nil || time.Now().After(s.Expires) {
		return nil
	}
	if _, ok := a.users[strings.ToLower(s.User)]; !ok && !s.PIN { // user deleted since login
		return nil
	}
	cp := *s
	return &cp
}

func (a *Auth) setCookie(w http.ResponseWriter, s *Session) {
	http.SetCookie(w, &http.Cookie{
		Name: sessionCookie, Value: s.Token, Path: "/", HttpOnly: true, Secure: a.secure,
		SameSite: http.SameSiteStrictMode, Expires: s.Expires, MaxAge: int(time.Until(s.Expires).Seconds()),
	})
}

func (a *Auth) clearCookie(w http.ResponseWriter) {
	http.SetCookie(w, &http.Cookie{Name: sessionCookie, Value: "", Path: "/", HttpOnly: true, Secure: a.secure,
		SameSite: http.SameSiteStrictMode, MaxAge: -1})
}

func randToken(n int) string {
	b := make([]byte, n)
	if _, err := rand.Read(b); err != nil {
		panic(err)
	}
	return base64.RawURLEncoding.EncodeToString(b)
}
