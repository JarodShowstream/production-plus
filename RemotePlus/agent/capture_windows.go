//go:build windows

package main

import (
	"fmt"
	"strconv"

	"showstream/remote/internal/proto"
)

// captureMethods: ddagrab (Desktop Duplication: GPU, low CPU, DPI-proof)
// first, gdigrab (GDI, works everywhere) as the fallback.
func captureMethods(pref string, mon proto.Monitor) []string {
	dda := mon.Adapter >= 0 && mon.Output >= 0
	switch pref {
	case "gdigrab":
		return []string{"gdigrab"}
	case "ddagrab":
		if dda {
			return []string{"ddagrab"}
		}
	}
	if dda {
		return []string{"ddagrab", "gdigrab"}
	}
	return []string{"gdigrab"}
}

func captureArgs(method string, mon proto.Monitor, fps, outW, outH int, cursor bool) []string {
	scale := fmt.Sprintf("scale=%d:%d:flags=fast_bilinear,format=nv12", outW, outH)
	draw := "0"
	if cursor {
		draw = "1"
	}
	if method == "ddagrab" {
		return []string{
			"-init_hw_device", fmt.Sprintf("d3d11va=dda:%d", mon.Adapter), "-filter_hw_device", "dda",
			"-filter_complex", fmt.Sprintf("ddagrab=output_idx=%d:framerate=%d:draw_mouse=%s,hwdownload,format=bgra,%s[v]", mon.Output, fps, draw, scale),
			"-map", "[v]",
		}
	}
	return []string{
		"-f", "gdigrab", "-framerate", strconv.Itoa(fps), "-draw_mouse", draw,
		"-offset_x", strconv.Itoa(mon.X), "-offset_y", strconv.Itoa(mon.Y),
		"-video_size", fmt.Sprintf("%dx%d", mon.W, mon.H), "-i", "desktop",
		"-vf", scale,
	}
}
