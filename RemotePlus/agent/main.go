// Remote+ agent (RemotePlus.exe): runs on each show machine in the
// logged-in user's session. Captures the screen with the bundled ffmpeg
// (H.264), injects mouse/keyboard input, reports vMix + system status, and
// connects out to the shop server. Configured by command line only; it never
// installs, schedules or updates anything itself.
package main

import (
	"bytes"
	"errors"
	"flag"
	"fmt"
	"io"
	"log"
	"net/url"
	"os"
	"path/filepath"
	"strings"
)

var version = "0.3.0"

// Config comes from the command line.
type Config struct {
	Server     string // wss://remote.example.com (https:// accepted)
	TokenFile  string // text file holding the agent token
	ID         string // machine id: Windows PC name, lower-case
	Name       string // display name: PC name
	FFmpeg     string // override path to ffmpeg.exe
	Encoder    string // auto | h264_nvenc | h264_qsv | h264_amf | h264_mf | libopenh264 | libx264
	Capture    string // auto | ddagrab | gdigrab
	VMixAPI    string
	StatusPort int  // 127.0.0.1 status endpoint, 0 = off
	Insecure   bool // accept any TLS cert (testing only)
	ViewOnly   bool // never accept remote input on this machine
	Supervise  bool // SYSTEM task: keep an agent running on the screen that has input (supervise_windows.go)
	Follow     bool // started by the supervisor: exit when input moves to another desktop
}

const defaultVMixAPI = "http://127.0.0.1:8088/api"

func exeDir() string {
	p, err := os.Executable()
	if err != nil {
		return "."
	}
	return filepath.Dir(p)
}

func setupLogging(path string) {
	os.MkdirAll(filepath.Dir(path), 0o755)
	if st, err := os.Stat(path); err == nil && st.Size() > 5<<20 {
		os.Remove(path + ".1")
		os.Rename(path, path+".1")
	}
	f, err := os.OpenFile(path, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o644)
	if err != nil {
		return
	}
	// File first: in a windowless build stderr may be invalid.
	log.SetOutput(io.MultiWriter(f, os.Stderr))
}

func normalizeServer(s string) (string, error) {
	s = strings.TrimRight(strings.TrimSpace(s), "/")
	switch {
	case strings.HasPrefix(s, "https://"):
		s = "wss://" + strings.TrimPrefix(s, "https://")
	case strings.HasPrefix(s, "http://"):
		s = "ws://" + strings.TrimPrefix(s, "http://")
	}
	u, err := url.Parse(s)
	if err != nil || (u.Scheme != "ws" && u.Scheme != "wss") || u.Host == "" {
		return "", fmt.Errorf("--server must look like https://remote.example.com (got %q)", s)
	}
	return s, nil
}

// readToken reads the token file fresh (Production+ may rewrite it when the
// token is rotated; we pick it up on the next reconnect).
func readToken(path string) (string, error) {
	b, err := os.ReadFile(path)
	if err != nil {
		return "", err
	}
	b = bytes.TrimPrefix(b, []byte("\xef\xbb\xbf"))
	t := strings.TrimSpace(string(b))
	if t == "" {
		return "", errors.New("token file is empty")
	}
	return t, nil
}

func sanitizeID(s string) string {
	var b strings.Builder
	for _, r := range strings.ToLower(strings.TrimSpace(s)) {
		if (r >= 'a' && r <= 'z') || (r >= '0' && r <= '9') || r == '-' || r == '_' || r == '.' {
			b.WriteRune(r)
		}
	}
	out := b.String()
	if len(out) > 64 {
		out = out[:64]
	}
	if out == "" {
		out = "machine"
	}
	return out
}

func parseFlags(args []string) (Config, bool, string, error) {
	var c Config
	fs := flag.NewFlagSet("RemotePlus", flag.ContinueOnError)
	fs.SetOutput(io.Discard)
	fs.StringVar(&c.Server, "server", "", "server URL, e.g. https://remote.example.com")
	fs.StringVar(&c.TokenFile, "token-file", "", "file containing the agent token")
	logPath := fs.String("log", filepath.Join(exeDir(), "agent.log"), "log file")
	fs.StringVar(&c.Name, "name", "", "display name (default: Windows PC name)")
	fs.StringVar(&c.FFmpeg, "ffmpeg", "", "path to ffmpeg.exe (default: next to this exe)")
	fs.StringVar(&c.Encoder, "encoder", "auto", "auto | h264_nvenc | h264_qsv | h264_amf | h264_mf | libopenh264")
	fs.StringVar(&c.Capture, "capture", "auto", "auto | ddagrab | gdigrab")
	fs.StringVar(&c.VMixAPI, "vmix-api", defaultVMixAPI, "vMix web API URL")
	fs.IntVar(&c.StatusPort, "status-port", 47215, "local status endpoint on 127.0.0.1 (0 = off)")
	fs.BoolVar(&c.ViewOnly, "view-only", false, "never accept remote mouse/keyboard on this machine")
	fs.BoolVar(&c.Insecure, "insecure", false, "accept any TLS certificate (testing only)")
	fs.BoolVar(&c.Supervise, "supervise", false, "run as the SYSTEM admin-prompt helper (install-agent.ps1 sets this up)")
	fs.BoolVar(&c.Follow, "follow-desktop", false, "exit when Windows switches desktops (used by --supervise)")
	showVersion := fs.Bool("version", false, "print version and exit")
	if err := fs.Parse(args); err != nil {
		return c, false, *logPath, err
	}
	if *showVersion {
		return c, true, *logPath, nil
	}
	var err error
	if c.Server, err = normalizeServer(c.Server); err != nil {
		return c, false, *logPath, err
	}
	if c.TokenFile == "" {
		return c, false, *logPath, errors.New("--token-file is required")
	}
	h := hostname()
	c.ID = sanitizeID(h)
	if c.Name == "" {
		c.Name = strings.ToUpper(strings.TrimSpace(h))
	}
	return c, false, *logPath, nil
}

func main() {
	cfg, showVersion, logPath, err := parseFlags(os.Args[1:])
	if showVersion {
		fmt.Println(version)
		return
	}
	setupLogging(logPath)
	if err != nil {
		log.Fatalf("bad arguments: %v (usage: RemotePlus.exe --server https://host --token-file <path> --log <path>)", err)
	}
	if cfg.Supervise {
		supervise(os.Args[1:])
		return
	}
	if !singleInstance() {
		log.Println("another RemotePlus is already running in this session; exiting")
		return // exit code 0
	}
	killChildrenWithUs()
	initDPI()
	a := newAgent(cfg)
	log.Printf("Remote+ agent %s starting as %q (%s) -> %s, ffmpeg %q",
		version, cfg.Name, cfg.ID, cfg.Server, a.ffmpeg)
	if cfg.StatusPort > 0 {
		go a.serveStatus(cfg.StatusPort)
	}
	if cfg.Follow {
		go followDesktop()
	}
	a.run()
}
