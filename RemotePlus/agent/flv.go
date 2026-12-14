package main

import (
	"bufio"
	"encoding/binary"
	"errors"
	"io"

	"showstream/remote/internal/proto"
)

// ffmpeg writes FLV to stdout: every encoded frame arrives as one tag with an
// explicit size, so frames are delimited exactly with no added latency.

var errBadAVC = errors.New("malformed H.264 data")

type flvTag struct {
	Type byte
	TS   uint32
	Data []byte
}

type flvReader struct{ r *bufio.Reader }

func newFLVReader(r io.Reader) (*flvReader, error) {
	br := bufio.NewReaderSize(r, 256<<10)
	hdr := make([]byte, 9)
	if _, err := io.ReadFull(br, hdr); err != nil {
		return nil, err
	}
	if string(hdr[:3]) != "FLV" {
		return nil, errors.New("ffmpeg output is not FLV")
	}
	off := binary.BigEndian.Uint32(hdr[5:9])
	if off < 9 || off > 4096 {
		return nil, errors.New("bad FLV header")
	}
	if _, err := br.Discard(int(off) - 9 + 4); err != nil { // rest of header + PreviousTagSize0
		return nil, err
	}
	return &flvReader{r: br}, nil
}

func (f *flvReader) Next() (flvTag, error) {
	var th [11]byte
	if _, err := io.ReadFull(f.r, th[:]); err != nil {
		return flvTag{}, err
	}
	size := int(th[1])<<16 | int(th[2])<<8 | int(th[3])
	ts := uint32(th[7])<<24 | uint32(th[4])<<16 | uint32(th[5])<<8 | uint32(th[6])
	data := make([]byte, size)
	if _, err := io.ReadFull(f.r, data); err != nil {
		return flvTag{}, err
	}
	if _, err := f.r.Discard(4); err != nil {
		return flvTag{}, err
	}
	return flvTag{Type: th[0] & 0x1f, TS: ts, Data: data}, nil
}

// parseAVCC reads an AVCDecoderConfigurationRecord.
func parseAVCC(b []byte) (sps, pps [][]byte, lenSize int, err error) {
	if len(b) < 7 || b[0] != 1 {
		return nil, nil, 0, errBadAVC
	}
	lenSize = int(b[4]&3) + 1
	p := 6
	readList := func(n int) ([][]byte, error) {
		var out [][]byte
		for i := 0; i < n; i++ {
			if p+2 > len(b) {
				return nil, errBadAVC
			}
			l := int(binary.BigEndian.Uint16(b[p:]))
			p += 2
			if l == 0 || p+l > len(b) {
				return nil, errBadAVC
			}
			out = append(out, append([]byte(nil), b[p:p+l]...))
			p += l
		}
		return out, nil
	}
	if sps, err = readList(int(b[5] & 0x1f)); err != nil {
		return
	}
	if p >= len(b) {
		return nil, nil, 0, errBadAVC
	}
	n := int(b[p])
	p++
	pps, err = readList(n)
	return
}

// splitLengthPrefixed splits AVCC sample data into NAL units.
func splitLengthPrefixed(b []byte, lenSize int) ([][]byte, error) {
	var out [][]byte
	for len(b) > 0 {
		if len(b) < lenSize {
			return nil, errBadAVC
		}
		l := 0
		for i := 0; i < lenSize; i++ {
			l = l<<8 | int(b[i])
		}
		b = b[lenSize:]
		if l > len(b) {
			return nil, errBadAVC
		}
		if l > 0 {
			out = append(out, b[:l])
		}
		b = b[l:]
	}
	return out, nil
}

// avcState tracks parameter sets across frames.
type avcState struct {
	lenSize int
	sps     [][]byte
	pps     [][]byte
}

// frame turns one FLV AVC video tag into a wire packet. ok=false for tags
// that carry no picture (sequence headers, end-of-sequence).
func (s *avcState) frame(tag flvTag, tsMicros uint64) (pkt []byte, key bool, ok bool) {
	d := tag.Data
	if tag.Type != 9 || len(d) < 5 || d[0]&0x0f != 7 {
		return nil, false, false
	}
	switch d[1] {
	case 0:
		if sps, pps, ls, err := parseAVCC(d[5:]); err == nil {
			s.sps, s.pps, s.lenSize = sps, pps, ls
		}
		return nil, false, false
	case 1:
	default:
		return nil, false, false
	}
	if s.lenSize == 0 {
		s.lenSize = 4
	}
	nals, err := splitLengthPrefixed(d[5:], s.lenSize)
	if err != nil || len(nals) == 0 {
		return nil, false, false
	}
	key = d[0]>>4 == 1
	var inSPS, inPPS [][]byte
	for _, n := range nals {
		switch n[0] & 0x1f {
		case 5:
			key = true
		case 7:
			inSPS = append(inSPS, n)
		case 8:
			inPPS = append(inPPS, n)
		}
	}
	if len(inSPS) > 0 && len(inPPS) > 0 { // in-band parameter sets win
		s.sps, s.pps = copyAll(inSPS), copyAll(inPPS)
	}
	if key && (len(s.sps) == 0 || len(s.pps) == 0) {
		return nil, false, false // undecodable without parameter sets
	}
	size := proto.HeaderLen
	if key {
		for _, n := range s.sps {
			size += 4 + len(n)
		}
		for _, n := range s.pps {
			size += 4 + len(n)
		}
	}
	for _, n := range nals {
		size += 4 + len(n)
	}
	pkt = make([]byte, proto.HeaderLen, size)
	pkt[0] = proto.PktVideo
	if key {
		pkt[1] = proto.FlagKey
	}
	binary.BigEndian.PutUint64(pkt[2:10], tsMicros)
	add := func(n []byte) {
		pkt = append(pkt, 0, 0, 0, 1)
		pkt = append(pkt, n...)
	}
	if key {
		for _, n := range s.sps {
			add(n)
		}
		for _, n := range s.pps {
			add(n)
		}
	}
	for _, n := range nals {
		switch n[0] & 0x1f {
		case 6, 7, 8, 9, 12: // SEI, SPS, PPS, AUD, filler: not needed (params sent above)
			continue
		}
		add(n)
	}
	return pkt, key, true
}

func copyAll(in [][]byte) [][]byte {
	out := make([][]byte, len(in))
	for i, b := range in {
		out[i] = append([]byte(nil), b...)
	}
	return out
}
