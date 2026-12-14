package ws

import (
	"bytes"
	"context"
	"crypto/rand"
	"errors"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

func echoServer(t *testing.T) *httptest.Server {
	return httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		c, err := Upgrade(w, r, nil)
		if err != nil {
			return
		}
		defer c.Close()
		for {
			op, data, err := c.ReadMessage()
			if err != nil {
				return
			}
			if err := c.WriteMessage(op, data); err != nil {
				return
			}
		}
	}))
}

func TestEchoSizes(t *testing.T) {
	srv := echoServer(t)
	defer srv.Close()
	c, err := Dial(context.Background(), "ws"+strings.TrimPrefix(srv.URL, "http")+"/x?y=1", DialOptions{})
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	for _, n := range []int{0, 1, 125, 126, 127, 8191, 8192, 8193, 65535, 65536, 70000, 1 << 20} {
		msg := make([]byte, n)
		rand.Read(msg)
		op := OpBinary
		if n%2 == 1 {
			op = OpText
			for i := range msg {
				msg[i] = 'a' + byte(i%26)
			}
		}
		if err := c.WriteMessage(op, msg); err != nil {
			t.Fatal(err)
		}
		c.SetReadDeadline(time.Now().Add(5 * time.Second))
		gop, got, err := c.ReadMessage()
		if err != nil {
			t.Fatalf("size %d: %v", n, err)
		}
		if gop != op || !bytes.Equal(got, msg) {
			t.Fatalf("size %d: mismatch (op %d vs %d, len %d)", n, gop, op, len(got))
		}
	}
}

func TestPingPongAndClose(t *testing.T) {
	pinged := make(chan struct{}, 1)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		c, err := Upgrade(w, r, nil)
		if err != nil {
			return
		}
		c.SetPongHandler(func() { pinged <- struct{}{} })
		c.WriteMessage(OpPing, []byte("hi"))
		c.ReadMessage() // processes pong, then gets close
	}))
	defer srv.Close()
	c, err := Dial(context.Background(), "ws"+strings.TrimPrefix(srv.URL, "http"), DialOptions{})
	if err != nil {
		t.Fatal(err)
	}
	gotPing := make(chan struct{}, 1)
	c.SetPingHandler(func() { gotPing <- struct{}{} })
	go c.ReadMessage()
	select {
	case <-gotPing:
	case <-time.After(3 * time.Second):
		t.Fatal("client never saw ping")
	}
	select {
	case <-pinged:
	case <-time.After(3 * time.Second):
		t.Fatal("server never got pong")
	}
	c.Close()
}

func TestFragmentedMessage(t *testing.T) {
	got := make(chan []byte, 1)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		c, err := Upgrade(w, r, nil)
		if err != nil {
			return
		}
		_, data, err := c.ReadMessage()
		if err == nil {
			got <- data
		}
		c.Close()
	}))
	defer srv.Close()
	c, err := Dial(context.Background(), "ws"+strings.TrimPrefix(srv.URL, "http"), DialOptions{})
	if err != nil {
		t.Fatal(err)
	}
	// Hand-craft three masked frames: text "Hel" (FIN=0), ping (interleaved), cont "lo" (FIN=1)
	frames := [][]byte{
		mkFrame(false, OpText, []byte("Hel")),
		mkFrame(true, OpPing, []byte("p")),
		mkFrame(true, OpContinuation, []byte("lo")),
	}
	for _, f := range frames {
		c.nc.Write(f)
	}
	select {
	case d := <-got:
		if string(d) != "Hello" {
			t.Fatalf("got %q", d)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("timeout")
	}
}

func mkFrame(fin bool, op int, p []byte) []byte {
	b0 := byte(op)
	if fin {
		b0 |= 0x80
	}
	key := [4]byte{1, 2, 3, 4}
	f := []byte{b0, 0x80 | byte(len(p)), key[0], key[1], key[2], key[3]}
	m := append([]byte(nil), p...)
	maskBytes(m, key)
	return append(f, m...)
}

func TestRejectsBadOriginAndToken(t *testing.T) {
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		Upgrade(w, r, nil)
	}))
	defer srv.Close()
	h := http.Header{}
	h.Set("Origin", "https://evil.example")
	_, err := Dial(context.Background(), "ws"+strings.TrimPrefix(srv.URL, "http"), DialOptions{Header: h})
	var he *HandshakeError
	if !errors.As(err, &he) || he.Status != http.StatusForbidden {
		t.Fatalf("expected 403 handshake error, got %v", err)
	}
}

func TestReadLimit(t *testing.T) {
	res := make(chan error, 1)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		c, err := Upgrade(w, r, nil)
		if err != nil {
			return
		}
		c.SetReadLimit(100)
		_, _, err = c.ReadMessage()
		res <- err
	}))
	defer srv.Close()
	c, err := Dial(context.Background(), "ws"+strings.TrimPrefix(srv.URL, "http"), DialOptions{})
	if err != nil {
		t.Fatal(err)
	}
	c.WriteMessage(OpBinary, make([]byte, 101))
	select {
	case err := <-res:
		if err == nil {
			t.Fatal("expected error")
		}
	case <-time.After(3 * time.Second):
		t.Fatal("timeout")
	}
}
