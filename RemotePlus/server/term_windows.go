package main

import (
	"syscall"
	"unsafe"
)

// disableEcho hides typed characters (for password prompts) and returns a
// function that restores the console mode.
func disableEcho() func() {
	k32 := syscall.NewLazyDLL("kernel32.dll")
	getMode, setMode := k32.NewProc("GetConsoleMode"), k32.NewProc("SetConsoleMode")
	if getMode.Find() != nil || setMode.Find() != nil {
		return func() {}
	}
	h := uintptr(syscall.Stdin)
	var mode uint32
	if r, _, _ := getMode.Call(h, uintptr(unsafe.Pointer(&mode))); r == 0 {
		return func() {}
	}
	const enableEchoInput = 0x0004
	setMode.Call(h, uintptr(mode&^enableEchoInput))
	return func() { setMode.Call(h, uintptr(mode)) }
}
