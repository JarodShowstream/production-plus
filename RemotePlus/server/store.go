package main

import (
	"encoding/json"
	"fmt"
	"log"
	"os"
	"path/filepath"
	"sync"
	"time"
)

// MachineRecord is a remembered machine (so offline machines still show).
type MachineRecord struct {
	ID        string          `json:"id"`
	Name      string          `json:"name"`
	Group     string          `json:"group"`
	Hello     json.RawMessage `json:"hello,omitempty"`
	FirstSeen time.Time       `json:"firstSeen"`
	LastSeen  time.Time       `json:"lastSeen"`
}

// Store persists machine records to machines.json.
type Store struct{ path string }

func (s *Store) Load() []MachineRecord {
	b, err := os.ReadFile(s.path)
	if err != nil {
		return nil
	}
	var recs []MachineRecord
	if err := json.Unmarshal(b, &recs); err != nil {
		log.Printf("ignoring unreadable %s: %v", s.path, err)
		return nil
	}
	return recs
}

func (s *Store) Save(recs []MachineRecord) error {
	b, err := json.MarshalIndent(recs, "", "  ")
	if err != nil {
		return err
	}
	return writeFileAtomic(s.path, b, 0o600)
}

func writeFileAtomic(path string, data []byte, perm os.FileMode) error {
	tmp := path + ".tmp"
	if err := os.WriteFile(tmp, data, perm); err != nil {
		return err
	}
	return os.Rename(tmp, path)
}

// Audit is an append-only log of who did what.
type Audit struct {
	mu sync.Mutex
	f  *os.File
}

func openAudit(dir string) (*Audit, error) {
	f, err := os.OpenFile(filepath.Join(dir, "audit.log"), os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600)
	if err != nil {
		return nil, err
	}
	return &Audit{f: f}, nil
}

// Log writes one tab-separated line: time, user, ip, action, detail.
func (a *Audit) Log(user, ip, action, detail string) {
	line := fmt.Sprintf("%s\t%s\t%s\t%s\t%s\n", time.Now().Format(time.RFC3339), user, ip, action, detail)
	log.Print(line[:len(line)-1])
	if a == nil || a.f == nil {
		return
	}
	a.mu.Lock()
	a.f.WriteString(line)
	a.mu.Unlock()
}
