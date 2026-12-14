package main

import (
	"encoding/json"
	"sync"
	"time"

	"showstream/remote/internal/ws"
)

type outMsg struct {
	bin  bool
	data []byte
}

// Peer wraps a websocket with a bounded, non-blocking send queue drained by a
// single writer goroutine. A slow peer never blocks the hub.
type Peer struct {
	c    *ws.Conn
	send chan outMsg
	done chan struct{}
	once sync.Once
}

func newPeer(c *ws.Conn, queue int) *Peer {
	p := &Peer{c: c, send: make(chan outMsg, queue), done: make(chan struct{})}
	c.SetPongHandler(func() { c.SetReadDeadline(time.Now().Add(75 * time.Second)) })
	go p.writer()
	return p
}

func (p *Peer) writer() {
	ping := time.NewTicker(20 * time.Second)
	defer ping.Stop()
	for {
		select {
		case m := <-p.send:
			p.c.SetWriteDeadline(time.Now().Add(20 * time.Second))
			op := ws.OpText
			if m.bin {
				op = ws.OpBinary
			}
			if err := p.c.WriteMessage(op, m.data); err != nil {
				p.close()
				return
			}
		case <-ping.C:
			p.c.SetWriteDeadline(time.Now().Add(10 * time.Second))
			if err := p.c.WriteMessage(ws.OpPing, nil); err != nil {
				p.close()
				return
			}
		case <-p.done:
			return
		}
	}
}

// trySend queues a message; false if the queue is full or the peer is gone.
func (p *Peer) trySend(m outMsg) bool {
	select {
	case <-p.done:
		return false
	default:
	}
	select {
	case p.send <- m:
		return true
	default:
		return false
	}
}

func (p *Peer) sendJSON(v any) bool {
	b, err := json.Marshal(v)
	if err != nil {
		return false
	}
	return p.trySend(outMsg{data: b})
}

func (p *Peer) close() {
	p.once.Do(func() {
		close(p.done)
		p.c.Close()
	})
}
