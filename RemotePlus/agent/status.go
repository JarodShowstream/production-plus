package main

import (
	"encoding/xml"
	"io"
	"net/http"
	"path/filepath"
	"strconv"
	"strings"
	"time"

	"showstream/remote/internal/proto"
)

// Disk is one fixed drive.
type Disk struct {
	Drive   string  `json:"drive"`
	FreeGB  float64 `json:"freeGB"`
	TotalGB float64 `json:"totalGB"`
}

// GPUInfo comes from nvidia-smi when available.
type GPUInfo struct {
	Name string `json:"name"`
	Util int    `json:"util"`
	Temp int    `json:"temp"`
	Enc  int    `json:"enc"` // active NVENC sessions
}

// VMixStatus is read from vMix's local web API.
type VMixStatus struct {
	Running     bool    `json:"running"`
	API         bool    `json:"api"`
	Version     string  `json:"version,omitempty"`
	Edition     string  `json:"edition,omitempty"`
	Preset      string  `json:"preset,omitempty"`
	Active      string  `json:"active,omitempty"`
	Preview     string  `json:"preview,omitempty"`
	Inputs      int     `json:"inputs,omitempty"`
	Streaming   bool    `json:"streaming"`
	Recording   bool    `json:"recording"`
	External    bool    `json:"external"`
	Fullscreen  bool    `json:"fullscreen"`
	MultiCorder bool    `json:"multicorder"`
	MeterL      float64 `json:"meterL"`
	MeterR      float64 `json:"meterR"`
	Muted       bool    `json:"muted"`
}

// Status is sent to the server every 2 s.
type Status struct {
	Type     string          `json:"type"`
	Version  string          `json:"version"`
	CPU      float64         `json:"cpu"`
	Mem      float64         `json:"mem"`
	MemTotal float64         `json:"memTotalGB"`
	Disks    []Disk          `json:"disks,omitempty"`
	GPU      *GPUInfo        `json:"gpu,omitempty"`
	Uptime   int64           `json:"uptime"`
	VMix     VMixStatus      `json:"vmix"`
	Monitors []proto.Monitor `json:"monitors"`
	FFmpeg   bool            `json:"ffmpeg"`
	Encoders []string        `json:"encoders,omitempty"`
	ViewOnly bool            `json:"viewOnly,omitempty"`
	Drops    int64           `json:"drops"`
}

func (a *Agent) sendStatus(s *session) {
	st := Status{Type: "status", Version: version, FFmpeg: a.ffmpeg != "", ViewOnly: a.cfg.ViewOnly}
	st.CPU, st.Mem, st.MemTotal, st.Disks, st.Uptime = sysSample()
	st.GPU = gpuSample()
	st.Monitors = a.getMonitors(false)
	st.VMix = a.vmixStatus()
	st.Drops = a.drops.Swap(0)
	a.encMu.Lock()
	st.Encoders = append([]string(nil), a.encoders...)
	a.encMu.Unlock()
	s.sendJSON(st)
}

type vmixXML struct {
	Version     string `xml:"version"`
	Edition     string `xml:"edition"`
	Preset      string `xml:"preset"`
	Active      int    `xml:"active"`
	Preview     int    `xml:"preview"`
	Recording   string `xml:"recording"`
	External    string `xml:"external"`
	Streaming   string `xml:"streaming"`
	MultiCorder string `xml:"multiCorder"`
	Fullscreen  string `xml:"fullscreen"`
	Inputs      []struct {
		Number int    `xml:"number,attr"`
		Title  string `xml:"title,attr"`
	} `xml:"inputs>input"`
	Master struct {
		Muted   string `xml:"muted,attr"`
		MeterF1 string `xml:"meterF1,attr"`
		MeterF2 string `xml:"meterF2,attr"`
	} `xml:"audio>master"`
}

func xmlTrue(s string) bool { return strings.EqualFold(strings.TrimSpace(s), "true") }

func (a *Agent) vmixStatus() VMixStatus {
	v := VMixStatus{Running: processRunning("vmix64.exe", "vmix.exe")}
	// shortcut: the default 8088 plus 8089 (a common move off 8088, same as Production+'s VmixFinder); other ports need --vmix-api
	urls := []string{a.cfg.VMixAPI}
	if a.cfg.VMixAPI == defaultVMixAPI {
		urls = append(urls, "http://127.0.0.1:8089/api")
	}
	var resp *http.Response
	for _, u := range urls {
		r, err := a.vmix.Get(u)
		if err != nil {
			continue
		}
		if r.StatusCode == http.StatusOK {
			resp = r
			break
		}
		r.Body.Close()
	}
	if resp == nil {
		return v
	}
	defer resp.Body.Close()
	var x vmixXML
	if err := xml.NewDecoder(io.LimitReader(resp.Body, 8<<20)).Decode(&x); err != nil {
		return v
	}
	v.Running, v.API = true, true
	v.Version, v.Edition = x.Version, x.Edition
	if p := strings.TrimSpace(x.Preset); p != "" {
		base := filepath.Base(strings.ReplaceAll(p, `\`, "/"))
		v.Preset = strings.TrimSuffix(base, filepath.Ext(base))
	}
	v.Inputs = len(x.Inputs)
	for _, in := range x.Inputs {
		if in.Number == x.Active {
			v.Active = in.Title
		}
		if in.Number == x.Preview {
			v.Preview = in.Title
		}
	}
	v.Streaming, v.Recording, v.External = xmlTrue(x.Streaming), xmlTrue(x.Recording), xmlTrue(x.External)
	v.Fullscreen, v.MultiCorder = xmlTrue(x.Fullscreen), xmlTrue(x.MultiCorder)
	v.Muted = xmlTrue(x.Master.Muted)
	v.MeterL, _ = strconv.ParseFloat(x.Master.MeterF1, 64)
	v.MeterR, _ = strconv.ParseFloat(x.Master.MeterF2, 64)
	return v
}

// gpuCache throttles nvidia-smi to once every 30 s.
var gpuCache struct {
	at   time.Time
	info *GPUInfo
}

func parseNvidiaSMI(out string) *GPUInfo {
	line := strings.TrimSpace(strings.SplitN(strings.TrimSpace(out), "\n", 2)[0])
	f := strings.Split(line, ",")
	if len(f) < 3 {
		return nil
	}
	atoi := func(s string) int { n, _ := strconv.Atoi(strings.TrimSpace(s)); return n }
	g := &GPUInfo{Name: strings.TrimSpace(f[0]), Util: atoi(f[1]), Temp: atoi(f[2])}
	if len(f) > 3 {
		g.Enc = atoi(f[3])
	}
	return g
}
