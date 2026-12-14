// Package ws is a small, dependency-free WebSocket (RFC 6455) implementation:
// server upgrade, client dial, framing, fragmentation, ping/pong and close.
// Extensions (permessage-deflate) are never negotiated.
package ws

import (
	"bufio"
	"context"
	"crypto/rand"
	"crypto/sha1"
	"crypto/tls"
	"encoding/base64"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"time"
)

// Opcodes.
const (
	OpContinuation = 0x0
	OpText         = 0x1
	OpBinary       = 0x2
	OpClose        = 0x8
	OpPing         = 0x9
	OpPong         = 0xA
)

// Close codes.
const (
	CloseNormal        = 1000
	CloseGoingAway     = 1001
	CloseProtocolError = 1002
	CloseTooBig        = 1009
	closeNoStatus      = 1005
)

const acceptGUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"

// CloseError is returned by ReadMessage when the peer closed the connection.
type CloseError struct {
	Code int
	Text string
}

func (e *CloseError) Error() string { return fmt.Sprintf("ws: closed by peer (%d %s)", e.Code, e.Text) }

// Conn is a WebSocket connection. ReadMessage must be called from one goroutine;
// writes may be called from any goroutine.
type Conn struct {
	nc        net.Conn
	br        *bufio.Reader
	isClient  bool
	readLimit int64

	wmu       sync.Mutex
	closeOnce sync.Once

	hmu         sync.Mutex
	pingHandler func()
	pongHandler func()
}

func newConn(nc net.Conn, br *bufio.Reader, client bool) *Conn {
	if br == nil {
		br = bufio.NewReaderSize(nc, 64<<10)
	}
	return &Conn{nc: nc, br: br, isClient: client, readLimit: 32 << 20}
}

func acceptKey(key string) string {
	h := sha1.New()
	h.Write([]byte(key + acceptGUID))
	return base64.StdEncoding.EncodeToString(h.Sum(nil))
}

func headerHasToken(h http.Header, name, token string) bool {
	for _, v := range h.Values(name) {
		for _, t := range strings.Split(v, ",") {
			if strings.EqualFold(strings.TrimSpace(t), token) {
				return true
			}
		}
	}
	return false
}

// SameOrigin allows requests without an Origin header (non-browser clients)
// and browser requests whose Origin host matches the Host header.
func SameOrigin(r *http.Request) bool {
	o := r.Header.Get("Origin")
	if o == "" {
		return true
	}
	u, err := url.Parse(o)
	if err != nil {
		return false
	}
	return strings.EqualFold(u.Host, r.Host)
}

// Upgrade performs the server side of the handshake. checkOrigin may be nil
// (SameOrigin is used).
func Upgrade(w http.ResponseWriter, r *http.Request, checkOrigin func(*http.Request) bool) (*Conn, error) {
	fail := func(code int, msg string) (*Conn, error) {
		http.Error(w, msg, code)
		return nil, errors.New("ws: " + msg)
	}
	if r.Method != http.MethodGet {
		return fail(http.StatusMethodNotAllowed, "method not allowed")
	}
	if !headerHasToken(r.Header, "Connection", "upgrade") || !headerHasToken(r.Header, "Upgrade", "websocket") {
		return fail(http.StatusBadRequest, "not a websocket handshake")
	}
	if r.Header.Get("Sec-WebSocket-Version") != "13" {
		w.Header().Set("Sec-WebSocket-Version", "13")
		return fail(http.StatusUpgradeRequired, "unsupported websocket version")
	}
	key := strings.TrimSpace(r.Header.Get("Sec-WebSocket-Key"))
	if b, err := base64.StdEncoding.DecodeString(key); err != nil || len(b) != 16 {
		return fail(http.StatusBadRequest, "bad websocket key")
	}
	if checkOrigin == nil {
		checkOrigin = SameOrigin
	}
	if !checkOrigin(r) {
		return fail(http.StatusForbidden, "origin not allowed")
	}
	hj, ok := w.(http.Hijacker)
	if !ok {
		return fail(http.StatusInternalServerError, "connection cannot be upgraded")
	}
	nc, brw, err := hj.Hijack()
	if err != nil {
		return nil, err
	}
	nc.SetDeadline(time.Time{})
	resp := "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " +
		acceptKey(key) + "\r\n\r\n"
	nc.SetWriteDeadline(time.Now().Add(10 * time.Second))
	if _, err := nc.Write([]byte(resp)); err != nil {
		nc.Close()
		return nil, err
	}
	nc.SetWriteDeadline(time.Time{})
	return newConn(nc, brw.Reader, false), nil
}

// DialOptions configures Dial.
type DialOptions struct {
	Header    http.Header
	TLSConfig *tls.Config
	Timeout   time.Duration
}

// Dial opens a client connection to a ws:// or wss:// URL.
func Dial(ctx context.Context, rawURL string, opt DialOptions) (*Conn, error) {
	u, err := url.Parse(rawURL)
	if err != nil {
		return nil, err
	}
	useTLS := false
	switch u.Scheme {
	case "ws":
	case "wss":
		useTLS = true
	default:
		return nil, fmt.Errorf("ws: unsupported scheme %q", u.Scheme)
	}
	addr := u.Host
	if u.Port() == "" {
		port := "80"
		if useTLS {
			port = "443"
		}
		addr = net.JoinHostPort(u.Hostname(), port)
	}
	timeout := opt.Timeout
	if timeout <= 0 {
		timeout = 15 * time.Second
	}
	ctx, cancel := context.WithTimeout(ctx, timeout)
	defer cancel()
	d := &net.Dialer{KeepAlive: 30 * time.Second}
	nc, err := d.DialContext(ctx, "tcp", addr)
	if err != nil {
		return nil, err
	}
	if useTLS {
		cfg := &tls.Config{}
		if opt.TLSConfig != nil {
			cfg = opt.TLSConfig.Clone()
		}
		if cfg.ServerName == "" {
			cfg.ServerName = u.Hostname()
		}
		cfg.NextProtos = []string{"http/1.1"}
		tc := tls.Client(nc, cfg)
		if err := tc.HandshakeContext(ctx); err != nil {
			nc.Close()
			return nil, err
		}
		nc = tc
	}
	if dl, ok := ctx.Deadline(); ok {
		nc.SetDeadline(dl)
	}
	var kb [16]byte
	if _, err := rand.Read(kb[:]); err != nil {
		nc.Close()
		return nil, err
	}
	key := base64.StdEncoding.EncodeToString(kb[:])
	path := u.RequestURI()
	var b strings.Builder
	b.WriteString("GET " + path + " HTTP/1.1\r\n")
	b.WriteString("Host: " + u.Host + "\r\n")
	b.WriteString("Upgrade: websocket\r\nConnection: Upgrade\r\n")
	b.WriteString("Sec-WebSocket-Key: " + key + "\r\nSec-WebSocket-Version: 13\r\n")
	for k, vs := range opt.Header {
		for _, v := range vs {
			if strings.ContainsAny(k+v, "\r\n") {
				nc.Close()
				return nil, errors.New("ws: invalid header")
			}
			b.WriteString(k + ": " + v + "\r\n")
		}
	}
	b.WriteString("\r\n")
	if _, err := io.WriteString(nc, b.String()); err != nil {
		nc.Close()
		return nil, err
	}
	br := bufio.NewReaderSize(nc, 64<<10)
	req := &http.Request{Method: http.MethodGet, URL: u}
	resp, err := http.ReadResponse(br, req)
	if err != nil {
		nc.Close()
		return nil, err
	}
	if resp.StatusCode != http.StatusSwitchingProtocols ||
		!strings.EqualFold(resp.Header.Get("Upgrade"), "websocket") ||
		resp.Header.Get("Sec-WebSocket-Accept") != acceptKey(key) {
		body, _ := io.ReadAll(io.LimitReader(resp.Body, 512))
		resp.Body.Close()
		nc.Close()
		return nil, &HandshakeError{Status: resp.StatusCode, Body: strings.TrimSpace(string(body))}
	}
	nc.SetDeadline(time.Time{})
	return newConn(nc, br, true), nil
}

// HandshakeError is returned by Dial when the server refuses the upgrade.
type HandshakeError struct {
	Status int
	Body   string
}

func (e *HandshakeError) Error() string {
	return fmt.Sprintf("ws: handshake refused: HTTP %d %s", e.Status, e.Body)
}

// SetReadLimit sets the maximum size of a single message.
func (c *Conn) SetReadLimit(n int64) { c.readLimit = n }

// SetReadDeadline sets the read deadline on the underlying connection.
func (c *Conn) SetReadDeadline(t time.Time) error { return c.nc.SetReadDeadline(t) }

// SetWriteDeadline sets the write deadline on the underlying connection.
func (c *Conn) SetWriteDeadline(t time.Time) error { return c.nc.SetWriteDeadline(t) }

// SetPingHandler sets a callback run (on the reader goroutine) after each
// received ping has been answered.
func (c *Conn) SetPingHandler(f func()) { c.hmu.Lock(); c.pingHandler = f; c.hmu.Unlock() }

// SetPongHandler sets a callback run (on the reader goroutine) for each pong.
func (c *Conn) SetPongHandler(f func()) { c.hmu.Lock(); c.pongHandler = f; c.hmu.Unlock() }

// RemoteAddr returns the peer address.
func (c *Conn) RemoteAddr() net.Addr { return c.nc.RemoteAddr() }

func maskBytes(b []byte, key [4]byte) {
	k32 := binary.LittleEndian.Uint32(key[:])
	k64 := uint64(k32) | uint64(k32)<<32
	i := 0
	for ; i+8 <= len(b); i += 8 {
		binary.LittleEndian.PutUint64(b[i:], binary.LittleEndian.Uint64(b[i:])^k64)
	}
	for ; i < len(b); i++ {
		b[i] ^= key[i&3]
	}
}

type frameHeader struct {
	fin    bool
	op     int
	length int64
	masked bool
	mask   [4]byte
}

func (c *Conn) readHeader() (h frameHeader, err error) {
	var b [8]byte
	if _, err = io.ReadFull(c.br, b[:2]); err != nil {
		return
	}
	if b[0]&0x70 != 0 {
		return h, c.fail(CloseProtocolError, "reserved bits set")
	}
	h.fin = b[0]&0x80 != 0
	h.op = int(b[0] & 0x0f)
	h.masked = b[1]&0x80 != 0
	h.length = int64(b[1] & 0x7f)
	switch h.length {
	case 126:
		if _, err = io.ReadFull(c.br, b[:2]); err != nil {
			return
		}
		h.length = int64(binary.BigEndian.Uint16(b[:2]))
	case 127:
		if _, err = io.ReadFull(c.br, b[:8]); err != nil {
			return
		}
		v := binary.BigEndian.Uint64(b[:8])
		if v > 1<<62 {
			return h, c.fail(CloseProtocolError, "bad frame length")
		}
		h.length = int64(v)
	}
	if h.masked {
		if _, err = io.ReadFull(c.br, h.mask[:]); err != nil {
			return
		}
	}
	return h, nil
}

// ReadMessage reads the next text or binary message. Pings are answered
// automatically. A close from the peer is answered and returned as *CloseError.
func (c *Conn) ReadMessage() (op int, data []byte, err error) {
	msgOp := -1
	var buf []byte
	for {
		h, err := c.readHeader()
		if err != nil {
			return 0, nil, err
		}
		// Client frames must be masked; server frames must not be.
		if h.masked == c.isClient {
			return 0, nil, c.fail(CloseProtocolError, "bad masking")
		}
		if h.op >= 0x8 {
			if !h.fin || h.length > 125 {
				return 0, nil, c.fail(CloseProtocolError, "bad control frame")
			}
			p := make([]byte, h.length)
			if _, err := io.ReadFull(c.br, p); err != nil {
				return 0, nil, err
			}
			if h.masked {
				maskBytes(p, h.mask)
			}
			switch h.op {
			case OpPing:
				c.writeFrame(OpPong, p)
				c.hmu.Lock()
				f := c.pingHandler
				c.hmu.Unlock()
				if f != nil {
					f()
				}
			case OpPong:
				c.hmu.Lock()
				f := c.pongHandler
				c.hmu.Unlock()
				if f != nil {
					f()
				}
			case OpClose:
				code, text := closeNoStatus, ""
				if len(p) >= 2 {
					code = int(binary.BigEndian.Uint16(p))
					text = string(p[2:])
				}
				c.closeWith(CloseNormal)
				return 0, nil, &CloseError{Code: code, Text: text}
			default:
				return 0, nil, c.fail(CloseProtocolError, "unknown control opcode")
			}
			continue
		}
		switch h.op {
		case OpText, OpBinary:
			if msgOp != -1 {
				return 0, nil, c.fail(CloseProtocolError, "expected continuation frame")
			}
			msgOp = h.op
		case OpContinuation:
			if msgOp == -1 {
				return 0, nil, c.fail(CloseProtocolError, "unexpected continuation frame")
			}
		default:
			return 0, nil, c.fail(CloseProtocolError, "unknown opcode")
		}
		if int64(len(buf))+h.length > c.readLimit {
			return 0, nil, c.fail(CloseTooBig, "message too big")
		}
		start := len(buf)
		if need := start + int(h.length); need > cap(buf) {
			nb := make([]byte, start, need)
			copy(nb, buf)
			buf = nb
		}
		buf = buf[:start+int(h.length)]
		if _, err := io.ReadFull(c.br, buf[start:]); err != nil {
			return 0, nil, err
		}
		if h.masked {
			maskBytes(buf[start:], h.mask)
		}
		if h.fin {
			if buf == nil {
				buf = []byte{}
			}
			return msgOp, buf, nil
		}
	}
}

// WriteMessage writes a single-frame message. op is OpText, OpBinary or a
// control opcode.
func (c *Conn) WriteMessage(op int, data []byte) error {
	if op >= 0x8 && len(data) > 125 {
		return errors.New("ws: control frame too large")
	}
	return c.writeFrame(op, data)
}

func (c *Conn) writeFrame(op int, p []byte) error {
	c.wmu.Lock()
	defer c.wmu.Unlock()
	return c.writeFrameLocked(op, p)
}

func (c *Conn) writeFrameLocked(op int, p []byte) error {
	var hdr [14]byte
	hdr[0] = 0x80 | byte(op)
	n := len(p)
	hl := 2
	switch {
	case n <= 125:
		hdr[1] = byte(n)
	case n <= 0xFFFF:
		hdr[1] = 126
		binary.BigEndian.PutUint16(hdr[2:], uint16(n))
		hl = 4
	default:
		hdr[1] = 127
		binary.BigEndian.PutUint64(hdr[2:], uint64(n))
		hl = 10
	}
	if c.isClient {
		hdr[1] |= 0x80
		var key [4]byte
		if _, err := rand.Read(key[:]); err != nil {
			return err
		}
		copy(hdr[hl:], key[:])
		hl += 4
		frame := make([]byte, hl+n)
		copy(frame, hdr[:hl])
		copy(frame[hl:], p)
		maskBytes(frame[hl:], key)
		_, err := c.nc.Write(frame)
		return err
	}
	if n <= 8192 {
		frame := make([]byte, hl+n)
		copy(frame, hdr[:hl])
		copy(frame[hl:], p)
		_, err := c.nc.Write(frame)
		return err
	}
	bufs := net.Buffers{hdr[:hl], p}
	_, err := bufs.WriteTo(c.nc)
	return err
}

func (c *Conn) closeWith(code int) {
	c.closeOnce.Do(func() {
		if c.wmu.TryLock() {
			c.nc.SetWriteDeadline(time.Now().Add(time.Second))
			var p [2]byte
			binary.BigEndian.PutUint16(p[:], uint16(code))
			c.writeFrameLocked(OpClose, p[:])
			c.wmu.Unlock()
		}
		c.nc.Close()
	})
}

func (c *Conn) fail(code int, reason string) error {
	c.closeWith(code)
	return errors.New("ws: " + reason)
}

// Close sends a close frame (best effort) and closes the connection.
func (c *Conn) Close() error {
	c.closeWith(CloseNormal)
	return nil
}
