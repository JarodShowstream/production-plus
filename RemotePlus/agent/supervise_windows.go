//go:build windows

package main

import (
	"encoding/json"
	"log"
	"os"
	"path/filepath"
	"strings"
	"syscall"
	"time"
	"unsafe"
)

// The admin-prompt helper. Windows shows admin (UAC) prompts, the lock screen and the login screen on a
// separate "Winlogon" desktop that only SYSTEM can see or control. install-agent.ps1 registers a SYSTEM
// task that runs `RemotePlus.exe --supervise ...`; the supervisor keeps one agent running as SYSTEM in
// the console session, on whichever desktop has input, and restarts it on the other one when that changes.

var (
	modAdvapi32 = syscall.NewLazyDLL(filepath.Join(sys32, "advapi32.dll"))
	modWtsapi32 = syscall.NewLazyDLL(filepath.Join(sys32, "wtsapi32.dll"))
	modShell32  = syscall.NewLazyDLL(filepath.Join(sys32, "shell32.dll"))
	modOle32    = syscall.NewLazyDLL(filepath.Join(sys32, "ole32.dll"))

	procWTSGetActiveConsoleSessionId = modKernel32.NewProc("WTSGetActiveConsoleSessionId")
	procGetCurrentThreadId           = modKernel32.NewProc("GetCurrentThreadId")
	procDuplicateTokenEx             = modAdvapi32.NewProc("DuplicateTokenEx")
	procSetTokenInformation          = modAdvapi32.NewProc("SetTokenInformation")
	procWTSQueryUserToken            = modWtsapi32.NewProc("WTSQueryUserToken")
	procSHGetKnownFolderPath         = modShell32.NewProc("SHGetKnownFolderPath")
	procCoTaskMemFree                = modOle32.NewProc("CoTaskMemFree")
	procOpenInputDesktop             = modUser32.NewProc("OpenInputDesktop")
	procGetThreadDesktop             = modUser32.NewProc("GetThreadDesktop")
	procCloseDesktop                 = modUser32.NewProc("CloseDesktop")
	procGetUserObjectInformationW    = modUser32.NewProc("GetUserObjectInformationW")
)

// Agent exit codes that ask the supervisor to restart it on another desktop.
const (
	exitToDefault  = 20
	exitToWinlogon = 21
	noSession      = 0xFFFFFFFF
)

func supervise(args []string) {
	killChildrenWithUs() // stopping the task also ends the agent and its ffmpeg
	exe, err := os.Executable()
	if err != nil {
		log.Fatalf("supervisor: %v", err)
	}
	cmd := []string{syscall.EscapeArg(exe)}
	for _, a := range args {
		if strings.TrimLeft(a, "-") != "supervise" {
			cmd = append(cmd, syscall.EscapeArg(a))
		}
	}
	cmdline := strings.Join(append(cmd, "--follow-desktop"), " ")
	log.Printf("supervisor %s: running as SYSTEM, keeps the agent on the screen that has input", version)

	var proc syscall.Handle
	var sess uint32 = noSession
	desk, last, off := "default", time.Time{}, false
	for {
		cur := activeSession()
		if cur != noSession {
			off = userOff(cur, off)
		}
		if proc != 0 {
			if ev, _ := syscall.WaitForSingleObject(proc, 1000); ev == syscall.WAIT_OBJECT_0 {
				var code uint32
				syscall.GetExitCodeProcess(proc, &code)
				syscall.CloseHandle(proc)
				proc = 0
				switch code {
				case exitToDefault:
					desk, last = "default", time.Time{}
				case exitToWinlogon:
					desk, last = "winlogon", time.Time{}
				default:
					log.Printf("supervisor: agent exited (code %d)", code)
				}
			} else if cur != sess || off {
				log.Printf("supervisor: stopping the agent (session %d -> %d, off %v)", sess, cur, off)
				syscall.TerminateProcess(proc, 1)
				syscall.WaitForSingleObject(proc, 5000)
				syscall.CloseHandle(proc)
				proc, desk = 0, "default"
			}
			continue
		}
		if cur == noSession || off || time.Since(last) < 5*time.Second { // a crash is retried every 5 s
			time.Sleep(time.Second)
			continue
		}
		last = time.Now()
		h, err := startInSession(cur, desk, exe, cmdline)
		if err != nil {
			log.Printf("supervisor: starting the agent in session %d on %s: %v", cur, desk, err)
			continue
		}
		proc, sess = h, cur
	}
}

func activeSession() uint32 {
	r, _, _ := procWTSGetActiveConsoleSessionId.Call()
	return uint32(r)
}

// startInSession starts exe as SYSTEM in the user's session (a copy of our own token, moved there) on winsta0\<desk>.
func startInSession(sess uint32, desk, exe, cmdline string) (syscall.Handle, error) {
	var self syscall.Token
	if err := syscall.OpenProcessToken(syscall.Handle(^uintptr(0)) /* this process */, syscall.TOKEN_ALL_ACCESS, &self); err != nil {
		return 0, err
	}
	defer self.Close()
	var dup syscall.Token
	if r, _, err := procDuplicateTokenEx.Call(uintptr(self), 0x02000000 /* MAXIMUM_ALLOWED */, 0, 2 /* impersonation */, 1 /* primary */, uintptr(unsafe.Pointer(&dup))); r == 0 {
		return 0, err
	}
	defer dup.Close()
	if r, _, err := procSetTokenInformation.Call(uintptr(dup), 12 /* TokenSessionId */, uintptr(unsafe.Pointer(&sess)), 4); r == 0 {
		return 0, err
	}
	si := &syscall.StartupInfo{Desktop: syscall.StringToUTF16Ptr(`winsta0\` + desk)}
	si.Cb = uint32(unsafe.Sizeof(*si))
	var pi syscall.ProcessInformation
	err := syscall.CreateProcessAsUser(dup, syscall.StringToUTF16Ptr(exe), syscall.StringToUTF16Ptr(cmdline), nil, nil, false,
		0x08000000|0x20 /* no window, normal priority (the task itself runs below normal) */, nil,
		syscall.StringToUTF16Ptr(filepath.Dir(exe)), si, &pi)
	if err != nil {
		return 0, err
	}
	syscall.CloseHandle(pi.Thread)
	return pi.Process, nil
}

var folderRoamingAppData = struct {
	a    uint32
	b, c uint16
	d    [8]byte
}{0x3EB685DB, 0x65F9, 0x4CF6, [8]byte{0xA0, 0x3A, 0xE3, 0xEF, 0x65, 0x72, 0x9F, 0x3D}}

// userOff reads the "Turn off Remote+ on this PC" switch from the signed-in user's Production+ settings.
// With nobody signed in (login screen) it keeps the last answer.
func userOff(sess uint32, last bool) bool {
	var tok syscall.Token
	if r, _, _ := procWTSQueryUserToken.Call(uintptr(sess), uintptr(unsafe.Pointer(&tok))); r == 0 {
		return last
	}
	defer tok.Close()
	var p *uint16
	if r, _, _ := procSHGetKnownFolderPath.Call(uintptr(unsafe.Pointer(&folderRoamingAppData)), 0, uintptr(tok), uintptr(unsafe.Pointer(&p))); r != 0 {
		return last
	}
	dir := utf16PtrString(p)
	procCoTaskMemFree.Call(uintptr(unsafe.Pointer(p)))
	b, err := os.ReadFile(filepath.Join(dir, "ProductionPlus", "remote.json"))
	if err != nil {
		return false
	}
	var c struct{ Off bool }
	return json.Unmarshal(b, &c) == nil && c.Off
}

func utf16PtrString(p *uint16) string {
	n := 0
	for ptr := unsafe.Pointer(p); *(*uint16)(ptr) != 0; ptr = unsafe.Add(ptr, 2) {
		n++
	}
	return syscall.UTF16ToString(unsafe.Slice(p, n))
}

// followDesktop (agent started by the supervisor) exits as soon as Windows moves input to the other desktop:
// a process can only see and control the desktop it was started on, so the supervisor restarts it there.
func followDesktop() {
	tid, _, _ := procGetCurrentThreadId.Call()
	th, _, _ := procGetThreadDesktop.Call(tid)
	mine := desktopName(th)
	log.Printf("on the %s screen", mine)
	for range time.Tick(300 * time.Millisecond) {
		h, _, _ := procOpenInputDesktop.Call(0, 0, 0x0001 /* DESKTOP_READOBJECTS */)
		if h == 0 {
			continue
		}
		name := desktopName(h)
		procCloseDesktop.Call(h)
		if strings.EqualFold(name, mine) {
			continue
		}
		switch strings.ToLower(name) {
		case "default":
			log.Printf("back on the desktop: restarting there")
			os.Exit(exitToDefault)
		case "winlogon":
			log.Printf("Windows switched to the admin prompt / lock screen: restarting there")
			os.Exit(exitToWinlogon)
		}
	}
}

func desktopName(h uintptr) string {
	var buf [64]uint16
	var need uint32
	if r, _, _ := procGetUserObjectInformationW.Call(h, 2 /* UOI_NAME */, uintptr(unsafe.Pointer(&buf[0])), unsafe.Sizeof(buf), uintptr(unsafe.Pointer(&need))); r == 0 {
		return ""
	}
	return syscall.UTF16ToString(buf[:])
}
