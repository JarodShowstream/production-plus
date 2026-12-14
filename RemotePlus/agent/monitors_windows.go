//go:build windows

package main

import (
	"fmt"
	"path/filepath"
	"sort"
	"sync"
	"syscall"
	"unsafe"

	"showstream/remote/internal/proto"
)

var (
	modDXGI                 = syscall.NewLazyDLL(filepath.Join(sys32, "dxgi.dll"))
	procCreateDXGIFactory1  = modDXGI.NewProc("CreateDXGIFactory1")
	procEnumDisplayMonitors = modUser32.NewProc("EnumDisplayMonitors")
	procGetMonitorInfoW     = modUser32.NewProc("GetMonitorInfoW")
	procGetSystemMetrics    = modUser32.NewProc("GetSystemMetrics")
)

var iidIDXGIFactory1 = syscall.GUID{Data1: 0x770aae78, Data2: 0xf26f, Data3: 0x4dba,
	Data4: [8]byte{0xa8, 0x29, 0x25, 0x3c, 0x83, 0xd1, 0xb3, 0x87}}

type rect32 struct{ Left, Top, Right, Bottom int32 }

type dxgiOutputDesc struct {
	DeviceName         [32]uint16
	DesktopCoordinates rect32
	AttachedToDesktop  int32
	Rotation           uint32
	Monitor            uintptr
}

type dxgiAdapterDesc1 struct {
	Description                                                     [128]uint16
	VendorID, DeviceID, SubSysID, Revision                          uint32
	DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory uintptr
	LuidLow                                                         uint32
	LuidHigh                                                        int32
	Flags                                                           uint32
}

// vtbl returns method i of a COM object.
func vtbl(obj unsafe.Pointer, i int) uintptr {
	table := *(*unsafe.Pointer)(obj)
	return *(*uintptr)(unsafe.Add(table, uintptr(i)*unsafe.Sizeof(uintptr(0))))
}

func comRelease(obj unsafe.Pointer) {
	if obj != nil {
		syscall.SyscallN(vtbl(obj, 2), uintptr(obj))
	}
}

// dxgiMonitors lists desktop outputs with the adapter/output indexes that
// ffmpeg's ddagrab needs (hybrid laptops wire HDMI to a different GPU).
func dxgiMonitors() ([]proto.Monitor, error) {
	if err := procCreateDXGIFactory1.Find(); err != nil {
		return nil, err
	}
	var factory unsafe.Pointer
	hr, _, _ := syscall.SyscallN(procCreateDXGIFactory1.Addr(), uintptr(unsafe.Pointer(&iidIDXGIFactory1)), uintptr(unsafe.Pointer(&factory)))
	if int32(hr) < 0 || factory == nil {
		return nil, fmt.Errorf("CreateDXGIFactory1: 0x%08x", uint32(hr))
	}
	defer comRelease(factory)
	var mons []proto.Monitor
	for ai := 0; ai < 16; ai++ {
		var adapter unsafe.Pointer
		hr, _, _ := syscall.SyscallN(vtbl(factory, 12), uintptr(factory), uintptr(ai), uintptr(unsafe.Pointer(&adapter))) // EnumAdapters1
		if int32(hr) < 0 || adapter == nil {
			break
		}
		var ad dxgiAdapterDesc1
		syscall.SyscallN(vtbl(adapter, 10), uintptr(adapter), uintptr(unsafe.Pointer(&ad))) // GetDesc1
		gpu := syscall.UTF16ToString(ad.Description[:])
		for oi := 0; oi < 16; oi++ {
			var output unsafe.Pointer
			hr, _, _ := syscall.SyscallN(vtbl(adapter, 7), uintptr(adapter), uintptr(oi), uintptr(unsafe.Pointer(&output))) // EnumOutputs
			if int32(hr) < 0 || output == nil {
				break
			}
			var od dxgiOutputDesc
			syscall.SyscallN(vtbl(output, 7), uintptr(output), uintptr(unsafe.Pointer(&od))) // GetDesc
			comRelease(output)
			if od.AttachedToDesktop == 0 {
				continue
			}
			r := od.DesktopCoordinates
			mons = append(mons, proto.Monitor{Name: syscall.UTF16ToString(od.DeviceName[:]), X: int(r.Left), Y: int(r.Top),
				W: int(r.Right - r.Left), H: int(r.Bottom - r.Top), Adapter: ai, Output: oi, GPU: gpu})
		}
		comRelease(adapter)
	}
	return mons, nil
}

type monitorInfoEx struct {
	Size    uint32
	Monitor rect32
	Work    rect32
	Flags   uint32
	Device  [32]uint16
}

var (
	gdiMu   sync.Mutex
	gdiList []proto.Monitor
	enumCB  = syscall.NewCallback(func(hmon, hdc, lprc, lparam uintptr) uintptr {
		var mi monitorInfoEx
		mi.Size = uint32(unsafe.Sizeof(mi))
		if r, _, _ := procGetMonitorInfoW.Call(hmon, uintptr(unsafe.Pointer(&mi))); r != 0 {
			gdiList = append(gdiList, proto.Monitor{Name: syscall.UTF16ToString(mi.Device[:]), X: int(mi.Monitor.Left),
				Y: int(mi.Monitor.Top), W: int(mi.Monitor.Right - mi.Monitor.Left), H: int(mi.Monitor.Bottom - mi.Monitor.Top),
				Adapter: -1, Output: -1})
		}
		return 1
	})
)

func gdiMonitors() []proto.Monitor {
	gdiMu.Lock()
	defer gdiMu.Unlock()
	gdiList = nil
	procEnumDisplayMonitors.Call(0, 0, enumCB, 0)
	return append([]proto.Monitor(nil), gdiList...)
}

func listMonitors() []proto.Monitor {
	var mons []proto.Monitor
	if dx, err := dxgiMonitors(); err == nil && len(dx) > 0 {
		seen := map[string]bool{}
		for _, m := range dx {
			if !seen[m.Name] {
				seen[m.Name] = true
				mons = append(mons, m)
			}
		}
	} else {
		mons = gdiMonitors()
	}
	if len(mons) == 0 {
		w, _, _ := procGetSystemMetrics.Call(0) // SM_CXSCREEN
		h, _, _ := procGetSystemMetrics.Call(1) // SM_CYSCREEN
		mons = []proto.Monitor{{W: int(w), H: int(h), Adapter: -1, Output: -1}}
	}
	sort.SliceStable(mons, func(i, j int) bool {
		if mons[i].X != mons[j].X {
			return mons[i].X < mons[j].X
		}
		return mons[i].Y < mons[j].Y
	})
	for i := range mons {
		mons[i].Index = i
		mons[i].Primary = mons[i].X == 0 && mons[i].Y == 0 // the primary display is always at the origin
	}
	return mons
}

func virtualScreen() (x, y, w, h int) {
	gm := func(i uintptr) int { r, _, _ := procGetSystemMetrics.Call(i); return int(int32(r)) }
	return gm(76), gm(77), gm(78), gm(79) // SM_X/Y/CX/CYVIRTUALSCREEN
}
