//go:build !windows

// Non-Windows build: used for development and automated tests. Capture uses a
// synthetic ffmpeg test pattern per "display", input is logged, not injected.
package main

import (
	"bufio"
	"fmt"
	"log"
	"os"
	"os/exec"
	"strconv"
	"strings"
	"sync"
	"syscall"

	"showstream/remote/internal/proto"
)

func initDPI()            {}
func killChildrenWithUs() {}

// hostname can be faked in tests (SSR_FAKE_HOSTNAME=TUF7).
func hostname() string {
	if h := os.Getenv("SSR_FAKE_HOSTNAME"); h != "" {
		return h
	}
	h, _ := os.Hostname()
	return h
}

func processRunning(...string) bool { return false }
func gpuSample() *GPUInfo           { return nil }

var cpuPrev struct {
	idle, total uint64
	ok          bool
}
var sysMu sync.Mutex

func sysSample() (cpu, mem, memTotal float64, disks []Disk, uptime int64) {
	sysMu.Lock()
	defer sysMu.Unlock()
	if f, err := os.Open("/proc/stat"); err == nil {
		sc := bufio.NewScanner(f)
		if sc.Scan() {
			fs := strings.Fields(sc.Text())
			var total, idle uint64
			for i, v := range fs[1:] {
				n, _ := strconv.ParseUint(v, 10, 64)
				total += n
				if i == 3 || i == 4 {
					idle += n
				}
			}
			if cpuPrev.ok && total > cpuPrev.total {
				cpu = (1 - float64(idle-cpuPrev.idle)/float64(total-cpuPrev.total)) * 100
			}
			cpuPrev.idle, cpuPrev.total, cpuPrev.ok = idle, total, true
		}
		f.Close()
	}
	if b, err := os.ReadFile("/proc/meminfo"); err == nil {
		var tot, avail float64
		for _, line := range strings.Split(string(b), "\n") {
			fs := strings.Fields(line)
			if len(fs) >= 2 {
				v, _ := strconv.ParseFloat(fs[1], 64)
				switch fs[0] {
				case "MemTotal:":
					tot = v
				case "MemAvailable:":
					avail = v
				}
			}
		}
		if tot > 0 {
			mem = (1 - avail/tot) * 100
			memTotal = tot / (1 << 20)
		}
	}
	var st syscall.Statfs_t
	if syscall.Statfs("/", &st) == nil {
		disks = []Disk{{Drive: "/", FreeGB: float64(st.Bavail) * float64(st.Bsize) / (1 << 30),
			TotalGB: float64(st.Blocks) * float64(st.Bsize) / (1 << 30)}}
	}
	if b, err := os.ReadFile("/proc/uptime"); err == nil {
		f, _ := strconv.ParseFloat(strings.Fields(string(b))[0], 64)
		uptime = int64(f)
	}
	return
}

// SSR_FAKE_MONITORS="1920x1080,1280x720" defines the pretend displays.
func listMonitors() []proto.Monitor {
	spec := os.Getenv("SSR_FAKE_MONITORS")
	if spec == "" {
		spec = "1920x1080,1280x720"
	}
	var mons []proto.Monitor
	x := 0
	for i, part := range strings.Split(spec, ",") {
		var w, h int
		if _, err := fmt.Sscanf(strings.TrimSpace(part), "%dx%d", &w, &h); err != nil || w <= 0 || h <= 0 {
			continue
		}
		mons = append(mons, proto.Monitor{Index: i, Name: fmt.Sprintf("FAKE%d", i+1), X: x, Y: 0, W: w, H: h,
			Primary: x == 0, Adapter: -1, Output: -1})
		x += w
	}
	return mons
}

func captureMethods(string, proto.Monitor) []string { return []string{"test"} }

func captureArgs(method string, mon proto.Monitor, fps, outW, outH int, cursor bool) []string {
	src := "testsrc2"
	if mon.Index%2 == 1 {
		src = "smptehdbars"
	}
	return []string{"-re", "-f", "lavfi", "-i", fmt.Sprintf("%s=size=%dx%d:rate=%d", src, mon.W, mon.H, fps),
		"-vf", fmt.Sprintf("scale=%d:%d:flags=fast_bilinear,format=nv12", outW, outH)}
}

// Injector logs events instead of injecting them.
type Injector struct {
	mu    sync.Mutex
	moves int
}

func newInjector() *Injector { return &Injector{} }

func (in *Injector) Handle(e proto.InputEvent, mon proto.Monitor) {
	in.mu.Lock()
	defer in.mu.Unlock()
	if e.T == "mm" {
		in.moves++
		if in.moves%50 != 1 {
			return
		}
		log.Printf("input mm display=%d x=%.4f y=%.4f -> px %d,%d (moves so far: %d)", mon.Index+1, e.X, e.Y,
			mon.X+int(e.X*float64(mon.W-1)), mon.Y+int(e.Y*float64(mon.H-1)), in.moves)
		return
	}
	log.Printf("input %s b=%d d=%d c=%q k=%q s=%q display=%d", e.T, e.B, e.D, e.C, e.K, e.S, mon.Index+1)
}

func (in *Injector) ReleaseAll() { log.Printf("input release-all") }

var lockFile *os.File

// singleInstance: one agent per user (flock), like the named mutex on Windows.
func singleInstance() bool {
	f, err := os.OpenFile(fmt.Sprintf("%s/remoteplus-agent-%d-%s.lock", os.TempDir(), os.Getuid(), sanitizeID(hostname())), os.O_CREATE|os.O_RDWR, 0o600)
	if err != nil {
		return true
	}
	if syscall.Flock(int(f.Fd()), syscall.LOCK_EX|syscall.LOCK_NB) != nil {
		f.Close()
		return false
	}
	lockFile = f
	return true
}

// hideWindow (test builds): ffmpeg dies if the agent is killed, mirroring the
// Windows job object.
func hideWindow(cmd *exec.Cmd) {
	cmd.SysProcAttr = &syscall.SysProcAttr{Pdeathsig: syscall.SIGKILL}
}

func supervise([]string) { log.Fatal("--supervise is Windows only") }

func followDesktop() {}
