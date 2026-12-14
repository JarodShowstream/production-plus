// Package proto holds the wire types shared by the server and the agent.
package proto

// Version is bumped on incompatible protocol changes.
const Version = 1

// Binary video packet (agent -> server -> viewer):
//
//	[0]    PktVideo
//	[1]    flags (bit 0 = keyframe)
//	[2:10] timestamp in microseconds, big-endian uint64
//	[10:]  one H.264 access unit, Annex-B (keyframes carry SPS+PPS)
//
// Audio packets use the same header with [0] = PktAudio, flags 0 and one
// Opus packet (48 kHz stereo, 20 ms) as the payload.
const (
	PktVideo  = 1
	PktAudio  = 2
	FlagKey   = 1
	HeaderLen = 10
)

// Monitor describes one display on an agent machine. Coordinates are physical
// pixels on the Windows virtual desktop.
type Monitor struct {
	Index   int    `json:"index"`
	Name    string `json:"name"`
	X       int    `json:"x"`
	Y       int    `json:"y"`
	W       int    `json:"w"`
	H       int    `json:"h"`
	Primary bool   `json:"primary"`
	Adapter int    `json:"adapter"` // DXGI adapter index, -1 if unknown
	Output  int    `json:"output"`  // DXGI output index on that adapter, -1 if unknown
	GPU     string `json:"gpu,omitempty"`
}

// Quality is a streaming preset.
type Quality struct {
	Name string `json:"name"`
	MaxW int    `json:"maxW"`
	FPS  int    `json:"fps"`
	Kbps int    `json:"kbps"`
}

// Qualities are the presets the viewer can pick.
var Qualities = []Quality{
	{Name: "low", MaxW: 960, FPS: 15, Kbps: 1200},
	{Name: "med", MaxW: 1280, FPS: 20, Kbps: 2500},
	{Name: "high", MaxW: 1920, FPS: 30, Kbps: 6000},
	{Name: "max", MaxW: 1920, FPS: 60, Kbps: 10000},
}

// QualityByName returns the named preset, defaulting to "med".
func QualityByName(name string) Quality {
	for _, q := range Qualities {
		if q.Name == name {
			return q
		}
	}
	return Qualities[1]
}

// InputEvent is one mouse/keyboard event from a viewer.
//
//	mm  mouse move   X,Y normalised 0..1 within the streamed display
//	md  button down  B (0 left, 1 middle, 2 right)
//	mu  button up    B
//	wh  wheel        D (+120 = one notch up)
//	hw  h-wheel      D
//	kd  key down     C (KeyboardEvent.code), K (KeyboardEvent.key)
//	ku  key up       C, K
//	tx  type text    S
//	rs  release all held keys and buttons
type InputEvent struct {
	T string  `json:"t"`
	X float64 `json:"x,omitempty"`
	Y float64 `json:"y,omitempty"`
	B int     `json:"b,omitempty"`
	D int     `json:"d,omitempty"`
	C string  `json:"c,omitempty"`
	K string  `json:"k,omitempty"`
	S string  `json:"s,omitempty"`
}

// Control is a server -> agent message.
type Control struct {
	Type    string       `json:"type"` // start | stop | input | ping | audio (V = device, "" = off)
	Monitor int          `json:"monitor"`
	Quality string       `json:"quality,omitempty"`
	Events  []InputEvent `json:"e,omitempty"`
	T       float64      `json:"t,omitempty"`
	V       string       `json:"v,omitempty"`
}

// StreamState is an agent -> server message describing the capture.
type StreamState struct {
	Type    string `json:"type"`  // "stream"
	State   string `json:"state"` // starting | started | stopped | error
	Monitor int    `json:"monitor"`
	Quality string `json:"quality"`
	Width   int    `json:"width,omitempty"`
	Height  int    `json:"height,omitempty"`
	FPS     int    `json:"fps,omitempty"`
	Encoder string `json:"encoder,omitempty"`
	Capture string `json:"capture,omitempty"`
	Error   string `json:"error,omitempty"`
}
