//go:build windows

package main

import (
	"log"
	"syscall"
	"unsafe"
)

var (
	procCreateJobObjectW         = modKernel32.NewProc("CreateJobObjectW")
	procSetInformationJobObject  = modKernel32.NewProc("SetInformationJobObject")
	procAssignProcessToJobObject = modKernel32.NewProc("AssignProcessToJobObject")
	procGetCurrentProcess        = modKernel32.NewProc("GetCurrentProcess")
)

// JOBOBJECT_EXTENDED_LIMIT_INFORMATION (x64).
type jobExtendedLimits struct {
	PerProcessUserTimeLimit int64
	PerJobUserTimeLimit     int64
	LimitFlags              uint32
	MinimumWorkingSetSize   uintptr
	MaximumWorkingSetSize   uintptr
	ActiveProcessLimit      uint32
	Affinity                uintptr
	PriorityClass           uint32
	SchedulingClass         uint32
	IoCounters              [6]uint64
	ProcessMemoryLimit      uintptr
	JobMemoryLimit          uintptr
	PeakProcessMemoryUsed   uintptr
	PeakJobMemoryUsed       uintptr
}

var jobHandle uintptr

// killChildrenWithUs puts this process in a job object that kills every
// process in it when the last handle closes. If RemotePlus.exe is ended
// (Production+ update/uninstall, crash, Task Manager), its ffmpeg dies with it.
func killChildrenWithUs() {
	h, _, err := procCreateJobObjectW.Call(0, 0)
	if h == 0 {
		log.Printf("job object: %v (ffmpeg may outlive the agent if it is killed)", err)
		return
	}
	var info jobExtendedLimits
	info.LimitFlags = 0x2000 // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
	if r, _, err := procSetInformationJobObject.Call(h, 9 /* JobObjectExtendedLimitInformation */, uintptr(unsafe.Pointer(&info)), unsafe.Sizeof(info)); r == 0 {
		log.Printf("job object limits: %v", err)
		syscall.CloseHandle(syscall.Handle(h))
		return
	}
	self, _, _ := procGetCurrentProcess.Call()
	if r, _, err := procAssignProcessToJobObject.Call(h, self); r == 0 {
		log.Printf("job object assign: %v", err)
		syscall.CloseHandle(syscall.Handle(h))
		return
	}
	jobHandle = h // keep open for the life of the process
}
