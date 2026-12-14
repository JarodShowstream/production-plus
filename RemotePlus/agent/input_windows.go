//go:build windows

package main

import (
	"log"
	"math"
	"sync"
	"unicode/utf16"
	"unsafe"

	"showstream/remote/internal/proto"
)

var procSendInput = modUser32.NewProc("SendInput")

const (
	inputMouse    = 0
	inputKeyboard = 1

	mMove        = 0x0001
	mLeftDown    = 0x0002
	mLeftUp      = 0x0004
	mRightDown   = 0x0008
	mRightUp     = 0x0010
	mMiddleDown  = 0x0020
	mMiddleUp    = 0x0040
	mWheel       = 0x0800
	mHWheel      = 0x1000
	mVirtualDesk = 0x4000
	mAbsolute    = 0x8000

	kExtended = 0x0001
	kKeyUp    = 0x0002
	kUnicode  = 0x0004
	kScancode = 0x0008
)

// INPUT (x64, 40 bytes) with a MOUSEINPUT / KEYBDINPUT union member.
type mouseInput struct {
	Type      uint32
	_         uint32
	Dx, Dy    int32
	MouseData uint32
	Flags     uint32
	Time      uint32
	_         uint32
	ExtraInfo uintptr
}

type keybdInput struct {
	Type      uint32
	_         uint32
	Vk, Scan  uint16
	Flags     uint32
	Time      uint32
	_         uint32
	ExtraInfo uintptr
	_         [8]byte
}

// Injector turns viewer events into real mouse/keyboard input.
type Injector struct {
	mu      sync.Mutex
	keys    map[string]scanKey
	buttons map[int]bool
	warned  bool
}

func newInjector() *Injector {
	return &Injector{keys: map[string]scanKey{}, buttons: map[int]bool{}}
}

func (in *Injector) send(p unsafe.Pointer, n int) {
	r, _, err := procSendInput.Call(uintptr(n), uintptr(p), 40)
	if int(r) != n && !in.warned {
		in.warned = true
		log.Printf("SendInput was blocked (%v). If vMix runs as administrator the agent must too - reinstall with the installer script.", err)
	}
}

func (in *Injector) mouse(dx, dy int32, flags, data uint32) {
	mi := mouseInput{Type: inputMouse, Dx: dx, Dy: dy, MouseData: data, Flags: flags}
	in.send(unsafe.Pointer(&mi), 1)
}

func (in *Injector) keyEvent(sk scanKey, down bool) {
	f := uint32(kScancode)
	if sk.ext {
		f |= kExtended
	}
	if !down {
		f |= kKeyUp
	}
	ki := keybdInput{Type: inputKeyboard, Scan: sk.code, Flags: f}
	in.send(unsafe.Pointer(&ki), 1)
}

// Handle applies one viewer event. mon is the display being viewed; X/Y are
// relative to it.
func (in *Injector) Handle(e proto.InputEvent, mon proto.Monitor) {
	in.mu.Lock()
	defer in.mu.Unlock()
	switch e.T {
	case "mm":
		in.move(mon, e.X, e.Y)
	case "md", "mu":
		in.button(e.B, e.T == "md")
	case "wh":
		in.mouse(0, 0, mWheel, uint32(int32(e.D)))
	case "hw":
		in.mouse(0, 0, mHWheel, uint32(int32(e.D)))
	case "kd", "ku":
		in.key(e.C, e.K, e.T == "kd")
	case "tx":
		in.text(e.S)
	case "rs":
		in.releaseLocked()
	}
}

func (in *Injector) move(mon proto.Monitor, x, y float64) {
	px := float64(mon.X) + x*float64(max(mon.W-1, 1))
	py := float64(mon.Y) + y*float64(max(mon.H-1, 1))
	vx, vy, vw, vh := virtualScreen()
	if vw <= 1 || vh <= 1 {
		return
	}
	nx := int32(math.Round((px - float64(vx)) * 65535 / float64(vw-1)))
	ny := int32(math.Round((py - float64(vy)) * 65535 / float64(vh-1)))
	in.mouse(nx, ny, mMove|mAbsolute|mVirtualDesk, 0)
}

func buttonFlags(b int, down bool) uint32 {
	switch b {
	case 1:
		if down {
			return mMiddleDown
		}
		return mMiddleUp
	case 2:
		if down {
			return mRightDown
		}
		return mRightUp
	default:
		if down {
			return mLeftDown
		}
		return mLeftUp
	}
}

func (in *Injector) button(b int, down bool) {
	if down {
		in.buttons[b] = true
	} else {
		delete(in.buttons, b)
	}
	in.mouse(0, 0, buttonFlags(b, down), 0)
}

func (in *Injector) key(code, key string, down bool) {
	sk, ok := keymap[code]
	if !ok {
		if down && len([]rune(key)) == 1 {
			in.text(key)
		}
		return
	}
	if down {
		in.keys[code] = sk
	} else {
		delete(in.keys, code)
	}
	in.keyEvent(sk, down)
}

func (in *Injector) text(s string) {
	for _, r := range s {
		switch r {
		case '\r':
			continue
		case '\n':
			in.keyEvent(keymap["Enter"], true)
			in.keyEvent(keymap["Enter"], false)
			continue
		case '\t':
			in.keyEvent(keymap["Tab"], true)
			in.keyEvent(keymap["Tab"], false)
			continue
		}
		units := utf16.Encode([]rune{r})
		evs := make([]keybdInput, 0, 2*len(units))
		for _, u := range units {
			evs = append(evs, keybdInput{Type: inputKeyboard, Scan: u, Flags: kUnicode})
		}
		for _, u := range units {
			evs = append(evs, keybdInput{Type: inputKeyboard, Scan: u, Flags: kUnicode | kKeyUp})
		}
		in.send(unsafe.Pointer(&evs[0]), len(evs))
	}
}

func (in *Injector) releaseLocked() {
	for code, sk := range in.keys {
		in.keyEvent(sk, false)
		delete(in.keys, code)
	}
	for b := range in.buttons {
		in.mouse(0, 0, buttonFlags(b, false), 0)
		delete(in.buttons, b)
	}
}

// ReleaseAll lets go of every key and button we are holding.
func (in *Injector) ReleaseAll() {
	in.mu.Lock()
	in.releaseLocked()
	in.mu.Unlock()
}
