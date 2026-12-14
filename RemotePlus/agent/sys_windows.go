//go:build windows

package main

import (
	"context"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"
	"syscall"
	"time"
	"unsafe"
)

var (
	sys32 = func() string {
		root := os.Getenv("SystemRoot")
		if root == "" {
			root = `C:\Windows`
		}
		return filepath.Join(root, "System32")
	}()
	modKernel32 = syscall.NewLazyDLL(filepath.Join(sys32, "kernel32.dll"))
	modUser32   = syscall.NewLazyDLL(filepath.Join(sys32, "user32.dll"))

	procGetSystemTimes                = modKernel32.NewProc("GetSystemTimes")
	procGlobalMemoryStatusEx          = modKernel32.NewProc("GlobalMemoryStatusEx")
	procGetTickCount64                = modKernel32.NewProc("GetTickCount64")
	procGetLogicalDrives              = modKernel32.NewProc("GetLogicalDrives")
	procGetDriveTypeW                 = modKernel32.NewProc("GetDriveTypeW")
	procGetDiskFreeSpaceExW           = modKernel32.NewProc("GetDiskFreeSpaceExW")
	procCreateMutexW                  = modKernel32.NewProc("CreateMutexW")
	procSetProcessDpiAwarenessContext = modUser32.NewProc("SetProcessDpiAwarenessContext")
	procSetProcessDPIAware            = modUser32.NewProc("SetProcessDPIAware")
)

// initDPI makes all coordinates physical pixels (laptops run at 125-150 %).
func initDPI() {
	if procSetProcessDpiAwarenessContext.Find() == nil {
		const perMonitorAwareV2 = ^uintptr(3) // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 (-4)
		if r, _, _ := procSetProcessDpiAwarenessContext.Call(perMonitorAwareV2); r != 0 {
			return
		}
	}
	if procSetProcessDPIAware.Find() == nil {
		procSetProcessDPIAware.Call()
	}
}

var instanceMutex uintptr

func singleInstance() bool {
	name, _ := syscall.UTF16PtrFromString(`Local\RemotePlusAgent`)
	h, _, err := procCreateMutexW.Call(0, 0, uintptr(unsafe.Pointer(name)))
	if h == 0 {
		return true
	}
	instanceMutex = h
	if errno, ok := err.(syscall.Errno); ok && errno == 183 { // ERROR_ALREADY_EXISTS
		return false
	}
	return true
}

// hideWindow stops ffmpeg/nvidia-smi from flashing a console over the show.
func hideWindow(cmd *exec.Cmd) {
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true, CreationFlags: 0x08000000} // CREATE_NO_WINDOW
}

var sysMu sync.Mutex
var cpuPrev struct {
	idle, total uint64
	ok          bool
}

func ft(f syscall.Filetime) uint64 { return uint64(f.HighDateTime)<<32 | uint64(f.LowDateTime) }

func cpuPercent() float64 {
	var idle, kernel, user syscall.Filetime
	if r, _, _ := procGetSystemTimes.Call(uintptr(unsafe.Pointer(&idle)), uintptr(unsafe.Pointer(&kernel)), uintptr(unsafe.Pointer(&user))); r == 0 {
		return 0
	}
	i, t := ft(idle), ft(kernel)+ft(user) // kernel time includes idle
	prev := cpuPrev
	cpuPrev.idle, cpuPrev.total, cpuPrev.ok = i, t, true
	if !prev.ok || t <= prev.total {
		return 0
	}
	p := (1 - float64(i-prev.idle)/float64(t-prev.total)) * 100
	return min(100, max(0, p))
}

type memStatusEx struct {
	Length, MemoryLoad                       uint32
	TotalPhys, AvailPhys                     uint64
	TotalPageFile, AvailPageFile             uint64
	TotalVirtual, AvailVirtual, AvailExtVirt uint64
}

func fixedDisks() []Disk {
	mask, _, _ := procGetLogicalDrives.Call()
	var out []Disk
	for i := 0; i < 26; i++ {
		if mask&(1<<uint(i)) == 0 {
			continue
		}
		root := string(rune('A'+i)) + `:\`
		p, _ := syscall.UTF16PtrFromString(root)
		if t, _, _ := procGetDriveTypeW.Call(uintptr(unsafe.Pointer(p))); t != 3 { // DRIVE_FIXED
			continue
		}
		var free, total, totalFree uint64
		if r, _, _ := procGetDiskFreeSpaceExW.Call(uintptr(unsafe.Pointer(p)), uintptr(unsafe.Pointer(&free)),
			uintptr(unsafe.Pointer(&total)), uintptr(unsafe.Pointer(&totalFree))); r == 0 {
			continue
		}
		out = append(out, Disk{Drive: root[:2], FreeGB: float64(free) / (1 << 30), TotalGB: float64(total) / (1 << 30)})
	}
	return out
}

func sysSample() (cpu, mem, memTotal float64, disks []Disk, uptime int64) {
	sysMu.Lock()
	defer sysMu.Unlock()
	cpu = cpuPercent()
	var ms memStatusEx
	ms.Length = uint32(unsafe.Sizeof(ms))
	if r, _, _ := procGlobalMemoryStatusEx.Call(uintptr(unsafe.Pointer(&ms))); r != 0 {
		mem = float64(ms.MemoryLoad)
		memTotal = float64(ms.TotalPhys) / (1 << 30)
	}
	disks = fixedDisks()
	if procGetTickCount64.Find() == nil {
		r, _, _ := procGetTickCount64.Call()
		uptime = int64(r / 1000)
	}
	return
}

func processRunning(names ...string) bool {
	snap, err := syscall.CreateToolhelp32Snapshot(syscall.TH32CS_SNAPPROCESS, 0)
	if err != nil {
		return false
	}
	defer syscall.CloseHandle(snap)
	var pe syscall.ProcessEntry32
	pe.Size = uint32(unsafe.Sizeof(pe))
	if syscall.Process32First(snap, &pe) != nil {
		return false
	}
	for {
		exe := strings.ToLower(syscall.UTF16ToString(pe.ExeFile[:]))
		for _, n := range names {
			if exe == n {
				return true
			}
		}
		if syscall.Process32Next(snap, &pe) != nil {
			return false
		}
	}
}

var gpuMu sync.Mutex
var smiPath string
var smiOnce sync.Once

func gpuSample() *GPUInfo {
	gpuMu.Lock()
	defer gpuMu.Unlock()
	if time.Since(gpuCache.at) < 30*time.Second {
		return gpuCache.info
	}
	gpuCache.at = time.Now()
	smiOnce.Do(func() {
		for _, c := range []string{
			filepath.Join(sys32, "nvidia-smi.exe"),
			filepath.Join(os.Getenv("ProgramFiles"), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe"),
		} {
			if _, err := os.Stat(c); err == nil {
				smiPath = c
				return
			}
		}
	})
	if smiPath == "" {
		gpuCache.info = nil
		return nil
	}
	ctx, cancel := context.WithTimeout(context.Background(), 4*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, smiPath, "--query-gpu=name,utilization.gpu,temperature.gpu,encoder.stats.sessionCount",
		"--format=csv,noheader,nounits")
	hideWindow(cmd)
	out, err := cmd.Output()
	if err != nil {
		gpuCache.info = nil
		return nil
	}
	gpuCache.info = parseNvidiaSMI(string(out))
	return gpuCache.info
}

func hostname() string {
	h, _ := os.Hostname()
	return h
}
