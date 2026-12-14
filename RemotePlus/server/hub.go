package main

import (
	"encoding/json"
	"fmt"
	"log"
	"sort"
	"strings"
	"sync"
	"time"

	"showstream/remote/internal/proto"
)

const (
	maxGOPBytes  = 12 << 20
	maxGOPFrames = 400
	stopGrace    = 8 * time.Second
)

// StreamReq is the capture the viewers asked for.
type StreamReq struct {
	Monitor int    `json:"monitor"` // -1 = agent's primary display
	Quality string `json:"quality"`
}

// Machine is one agent (online or remembered).
type Machine struct {
	ID        string
	Name      string
	Group     string
	Hello     json.RawMessage
	Status    json.RawMessage
	FirstSeen time.Time
	LastSeen  time.Time

	agent    *Peer
	agentIP  string
	viewers  map[*Viewer]struct{}
	want     *StreamReq
	audio    string // audio device the viewers picked, "" = off
	stream   json.RawMessage
	gop      [][]byte
	gopBytes int
	stopT    *time.Timer
	stopGen  int
}

// Viewer is one browser watching a machine.
type Viewer struct {
	id      string
	user    string
	role    string
	ip      string
	peer    *Peer
	control bool
	needKey bool
	m       *Machine
}

// Hub owns all machines and routes traffic between agents and viewers.
type Hub struct {
	mu       sync.Mutex
	machines map[string]*Machine
	audit    *Audit
	store    *Store
	dirty    bool
}

func newHub(audit *Audit, store *Store) *Hub {
	h := &Hub{machines: map[string]*Machine{}, audit: audit, store: store}
	for _, r := range store.Load() {
		h.machines[r.ID] = &Machine{ID: r.ID, Name: r.Name, Group: r.Group, Hello: r.Hello,
			FirstSeen: r.FirstSeen, LastSeen: r.LastSeen, viewers: map[*Viewer]struct{}{}}
	}
	go h.saver()
	return h
}

func (h *Hub) saver() {
	for range time.Tick(5 * time.Second) {
		h.flush()
	}
}

func (h *Hub) flush() {
	h.mu.Lock()
	if !h.dirty {
		h.mu.Unlock()
		return
	}
	h.dirty = false
	recs := make([]MachineRecord, 0, len(h.machines))
	for _, m := range h.machines {
		last := m.LastSeen
		if m.agent != nil {
			last = time.Now()
		}
		recs = append(recs, MachineRecord{ID: m.ID, Name: m.Name, Group: m.Group, Hello: m.Hello, FirstSeen: m.FirstSeen, LastSeen: last})
	}
	h.mu.Unlock()
	if err := h.store.Save(recs); err != nil {
		log.Printf("saving machines: %v", err)
	}
}

func (h *Hub) machineLocked(id string) *Machine {
	m := h.machines[id]
	if m == nil {
		now := time.Now()
		m = &Machine{ID: id, Name: strings.ToUpper(id), FirstSeen: now, LastSeen: now, viewers: map[*Viewer]struct{}{}}
		h.machines[id] = m
	}
	return m
}

func (m *Machine) broadcast(v any) {
	b, err := json.Marshal(v)
	if err != nil {
		return
	}
	for vw := range m.viewers {
		vw.peer.trySend(outMsg{data: b})
	}
}

func (m *Machine) markNeedKey() {
	for v := range m.viewers {
		v.needKey = true
	}
}

func (m *Machine) resetStream() {
	m.stream = nil
	m.gop = nil
	m.gopBytes = 0
}

func (m *Machine) viewerList() []map[string]any {
	list := make([]map[string]any, 0, len(m.viewers))
	for v := range m.viewers {
		list = append(list, map[string]any{"id": v.id, "user": v.user, "control": v.control})
	}
	sort.Slice(list, func(i, j int) bool { return list[i]["user"].(string) < list[j]["user"].(string) })
	return list
}

func (m *Machine) broadcastViewers() {
	msg := map[string]any{"type": "viewers", "list": m.viewerList()}
	m.broadcast(msg)
	if m.agent != nil { // the agent shows "being viewed by" locally (status endpoint)
		m.agent.sendJSON(msg)
	}
}

func (v *Viewer) deliver(pkt []byte, key bool) {
	if v.needKey && !key {
		return
	}
	if v.peer.trySend(outMsg{bin: true, data: pkt}) {
		if key {
			v.needKey = false
		}
	} else {
		v.needKey = true // queue full: skip ahead to the next keyframe
	}
}

// ---- agents ----

func (h *Hub) agentUp(id string, p *Peer, ip string) *Machine {
	h.mu.Lock()
	defer h.mu.Unlock()
	m := h.machineLocked(id)
	if old := m.agent; old != nil {
		old.close()
	}
	m.agent, m.agentIP, m.LastSeen = p, ip, time.Now()
	m.resetStream()
	h.dirty = true
	if m.want != nil {
		if len(m.viewers) > 0 {
			p.sendJSON(proto.Control{Type: "start", Monitor: m.want.Monitor, Quality: m.want.Quality})
			m.markNeedKey()
		} else {
			m.want = nil
		}
	}
	if m.audio != "" {
		if len(m.viewers) > 0 {
			p.sendJSON(proto.Control{Type: "audio", V: m.audio})
		} else {
			m.audio = ""
		}
	}
	m.broadcast(map[string]any{"type": "agent", "online": true})
	p.sendJSON(map[string]any{"type": "viewers", "list": m.viewerList()})
	h.audit.Log("-", ip, "agent-online", id)
	return m
}

func (h *Hub) agentDown(m *Machine, p *Peer) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if m.agent != p {
		return
	}
	m.agent = nil
	m.LastSeen = time.Now()
	m.Status = nil
	m.resetStream()
	h.dirty = true
	m.broadcast(map[string]any{"type": "agent", "online": false})
	h.audit.Log("-", m.agentIP, "agent-offline", m.ID)
}

func (h *Hub) agentText(m *Machine, p *Peer, data []byte) {
	var env struct {
		Type  string  `json:"type"`
		Name  string  `json:"name"`
		Group string  `json:"group"`
		V     string  `json:"v"`
		T     float64 `json:"t"`
	}
	if json.Unmarshal(data, &env) != nil {
		return
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	if m.agent != p {
		return
	}
	m.LastSeen = time.Now()
	raw := json.RawMessage(data)
	switch env.Type {
	case "hello":
		if env.Name != "" {
			m.Name = clip(env.Name, 64)
		}
		m.Group = clip(env.Group, 64)
		m.Hello = raw
		h.dirty = true
		m.broadcast(map[string]any{"type": "hello", "hello": raw, "name": m.Name, "group": m.Group})
	case "status":
		m.Status = raw
		m.broadcast(map[string]any{"type": "status", "status": raw})
	case "stream":
		var st proto.StreamState
		json.Unmarshal(data, &st)
		switch st.State {
		case "starting":
			m.resetStream()
			m.markNeedKey()
		case "started":
			m.gop, m.gopBytes = nil, 0
			m.markNeedKey()
			if m.want != nil {
				m.want.Monitor, m.want.Quality = st.Monitor, st.Quality
			}
		}
		m.stream = raw
		m.broadcast(map[string]any{"type": "stream", "stream": raw})
	case "pong":
		for v := range m.viewers {
			if v.id == env.V {
				v.peer.sendJSON(map[string]any{"type": "pong", "t": env.T})
			}
		}
	}
}

func (h *Hub) agentVideo(m *Machine, p *Peer, data []byte) {
	if len(data) >= proto.HeaderLen && data[0] == proto.PktAudio {
		h.mu.Lock()
		if m.agent == p && m.audio != "" {
			for v := range m.viewers {
				v.peer.trySend(outMsg{bin: true, data: data})
			}
		}
		h.mu.Unlock()
		return
	}
	if len(data) < proto.HeaderLen || data[0] != proto.PktVideo {
		return
	}
	key := data[1]&proto.FlagKey != 0
	h.mu.Lock()
	defer h.mu.Unlock()
	if m.agent != p || m.want == nil {
		return
	}
	if key {
		m.gop, m.gopBytes = m.gop[:0], 0
	}
	if key || len(m.gop) > 0 {
		if m.gopBytes+len(data) <= maxGOPBytes && len(m.gop) < maxGOPFrames {
			m.gop = append(m.gop, data)
			m.gopBytes += len(data)
		} else {
			m.gop, m.gopBytes = nil, 0
		}
	}
	for v := range m.viewers {
		v.deliver(data, key)
	}
}

// ---- viewers ----

func (h *Hub) viewerJoin(id string, v *Viewer) bool {
	h.mu.Lock()
	defer h.mu.Unlock()
	m := h.machines[id]
	if m == nil {
		return false
	}
	v.m, v.needKey = m, true
	m.viewers[v] = struct{}{}
	if m.stopT != nil {
		m.stopT.Stop()
		m.stopT = nil
	}
	m.stopGen++
	v.peer.sendJSON(map[string]any{
		"type": "info", "id": m.ID, "name": m.Name, "group": m.Group, "online": m.agent != nil,
		"hello": m.Hello, "status": m.Status, "stream": m.stream, "want": m.want, "audio": m.audio,
		"you": v.id, "user": v.user, "role": v.role,
	})
	m.broadcastViewers()
	h.audit.Log(v.user, v.ip, "view", m.ID)
	return true
}

func (h *Hub) viewerLeave(v *Viewer) {
	h.mu.Lock()
	defer h.mu.Unlock()
	m := v.m
	if m == nil {
		return
	}
	if _, ok := m.viewers[v]; !ok {
		return
	}
	delete(m.viewers, v)
	if v.control && m.agent != nil {
		m.agent.sendJSON(proto.Control{Type: "input", Events: []proto.InputEvent{{T: "rs"}}})
	}
	m.broadcastViewers()
	h.audit.Log(v.user, v.ip, "leave", m.ID)
	if len(m.viewers) == 0 && (m.want != nil || m.audio != "") {
		if m.stopT != nil {
			m.stopT.Stop()
		}
		m.stopGen++
		gen := m.stopGen
		m.stopT = time.AfterFunc(stopGrace, func() { h.idleStop(m, gen) })
	}
}

func (h *Hub) idleStop(m *Machine, gen int) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if gen != m.stopGen || len(m.viewers) > 0 {
		return
	}
	if m.audio != "" {
		m.audio = ""
		if m.agent != nil {
			m.agent.sendJSON(proto.Control{Type: "audio"})
		}
	}
	if m.want == nil {
		return
	}
	m.stopT = nil
	m.want = nil
	m.resetStream()
	if m.agent != nil {
		m.agent.sendJSON(proto.Control{Type: "stop"})
	}
}

func (h *Hub) viewerText(v *Viewer, data []byte) {
	var msg struct {
		Type    string             `json:"type"`
		Monitor int                `json:"monitor"`
		Quality string             `json:"quality"`
		Join    bool               `json:"join"`
		On      bool               `json:"on"`
		E       []proto.InputEvent `json:"e"`
		T       float64            `json:"t"`
		Dev     string             `json:"dev"`
	}
	if json.Unmarshal(data, &msg) != nil {
		return
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	m := v.m
	if m == nil {
		return
	}
	switch msg.Type {
	case "start":
		h.startStream(m, v, msg.Monitor, msg.Quality, msg.Join)
	case "control":
		on := msg.On && v.role != "view"
		if msg.On && !on {
			v.peer.sendJSON(map[string]any{"type": "error", "error": "Your account is view-only."})
		}
		if on != v.control {
			v.control = on
			if !on && m.agent != nil {
				m.agent.sendJSON(proto.Control{Type: "input", Events: []proto.InputEvent{{T: "rs"}}})
			}
			m.broadcastViewers()
			action := "control-off"
			if on {
				action = "control-on"
			}
			h.audit.Log(v.user, v.ip, action, m.ID)
		}
		v.peer.sendJSON(map[string]any{"type": "control", "on": v.control})
	case "input":
		if !v.control || m.agent == nil {
			return
		}
		if evs := sanitizeEvents(msg.E); len(evs) > 0 {
			m.agent.sendJSON(proto.Control{Type: "input", Events: evs})
		}
	case "audio":
		dev := clip(msg.Dev, 128)
		if dev == m.audio {
			return
		}
		m.audio = dev
		if m.agent != nil {
			m.agent.sendJSON(proto.Control{Type: "audio", V: dev})
		}
		m.broadcast(map[string]any{"type": "audio", "dev": dev, "by": v.user})
		h.audit.Log(v.user, v.ip, "audio", fmt.Sprintf("%s %q", m.ID, dev))
	case "ping":
		if m.agent != nil {
			m.agent.sendJSON(proto.Control{Type: "ping", T: msg.T, V: v.id})
		} else {
			v.peer.sendJSON(map[string]any{"type": "pong", "t": msg.T, "agent": false})
		}
	}
}

func (h *Hub) startStream(m *Machine, v *Viewer, mon int, quality string, join bool) {
	q := proto.QualityByName(quality).Name
	if mon < -1 || mon > 15 {
		mon = -1
	}
	req := StreamReq{Monitor: mon, Quality: q}
	// join someone else's stream as it is; alone, your own pick wins (a stream left from another device must not override it)
	if m.want != nil && (*m.want == req || (join && len(m.viewers) > 1)) {
		h.catchUp(m, v)
		return
	}
	m.want = &req
	m.resetStream()
	m.markNeedKey()
	if m.agent != nil {
		m.agent.sendJSON(proto.Control{Type: "start", Monitor: mon, Quality: q})
	}
	m.broadcast(map[string]any{"type": "switch", "by": v.user, "monitor": mon, "quality": q})
	h.audit.Log(v.user, v.ip, "stream", fmt.Sprintf("%s monitor=%d quality=%s", m.ID, mon, q))
}

// catchUp sends the current stream state and the cached GOP so a new viewer
// starts drawing immediately instead of waiting for the next keyframe.
func (h *Hub) catchUp(m *Machine, v *Viewer) {
	if m.stream != nil {
		v.peer.sendJSON(map[string]any{"type": "stream", "stream": m.stream})
	}
	v.needKey = true
	for _, pkt := range m.gop {
		v.deliver(pkt, pkt[1]&proto.FlagKey != 0)
	}
}

var allowedEvents = map[string]bool{"mm": true, "md": true, "mu": true, "wh": true, "hw": true, "kd": true, "ku": true, "tx": true, "rs": true}

func sanitizeEvents(in []proto.InputEvent) []proto.InputEvent {
	if len(in) > 64 {
		in = in[:64]
	}
	out := make([]proto.InputEvent, 0, len(in))
	for _, e := range in {
		if !allowedEvents[e.T] {
			continue
		}
		e.X, e.Y = clamp01(e.X), clamp01(e.Y)
		if e.B < 0 || e.B > 2 {
			e.B = 0
		}
		if e.D > 1200 {
			e.D = 1200
		} else if e.D < -1200 {
			e.D = -1200
		}
		e.C, e.K = clip(e.C, 32), clip(e.K, 16)
		if len([]rune(e.S)) > 256 {
			e.S = string([]rune(e.S)[:256])
		}
		out = append(out, e)
	}
	return out
}

// ---- dashboard ----

// MachineView is what /api/machines returns per machine.
type MachineView struct {
	ID        string           `json:"id"`
	Name      string           `json:"name"`
	Group     string           `json:"group"`
	Online    bool             `json:"online"`
	FirstSeen time.Time        `json:"firstSeen"`
	LastSeen  time.Time        `json:"lastSeen"`
	AgentIP   string           `json:"agentIp,omitempty"`
	Status    json.RawMessage  `json:"status,omitempty"`
	Hello     json.RawMessage  `json:"hello,omitempty"`
	Viewers   []map[string]any `json:"viewers"`
	Streaming bool             `json:"streaming"`
}

func (h *Hub) snapshot(admin bool) []MachineView {
	h.mu.Lock()
	defer h.mu.Unlock()
	out := make([]MachineView, 0, len(h.machines))
	for _, m := range h.machines {
		mv := MachineView{ID: m.ID, Name: m.Name, Group: m.Group, Online: m.agent != nil, FirstSeen: m.FirstSeen,
			LastSeen: m.LastSeen, Hello: m.Hello, Viewers: m.viewerList(), Streaming: m.want != nil}
		if m.agent != nil {
			mv.LastSeen = time.Now()
			mv.Status = m.Status
			if admin {
				mv.AgentIP = m.agentIP
			}
		}
		out = append(out, mv)
	}
	sort.Slice(out, func(i, j int) bool { return out[i].ID < out[j].ID })
	return out
}

func (h *Hub) forget(id string) error {
	h.mu.Lock()
	defer h.mu.Unlock()
	m := h.machines[id]
	if m == nil {
		return fmt.Errorf("no such machine")
	}
	if m.agent != nil {
		return fmt.Errorf("machine is online")
	}
	delete(h.machines, id)
	h.dirty = true
	return nil
}

func clamp01(f float64) float64 {
	if f != f || f < 0 { // NaN or negative
		return 0
	}
	if f > 1 {
		return 1
	}
	return f
}

func clip(s string, n int) string {
	s = strings.TrimSpace(s)
	if len(s) > n {
		s = s[:n]
	}
	return s
}
