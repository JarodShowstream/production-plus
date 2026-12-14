// watch signs in with the team PIN and watches one machine for a while
// (load testing / measurements). go run ./tools/watch -pin 123456 -id tuf7
package main

import (
	"bytes"
	"context"
	"encoding/json"
	"flag"
	"fmt"
	"net/http"
	"net/http/cookiejar"
	"strings"
	"time"

	"showstream/remote/internal/ws"
)

func main() {
	base := flag.String("base", "http://127.0.0.1:18080", "server")
	pin := flag.String("pin", "", "team PIN")
	id := flag.String("id", "tuf7", "machine")
	name := flag.String("name", "watcher", "name")
	q := flag.String("quality", "med", "low|med|high")
	secs := flag.Int("secs", 20, "seconds")
	flag.Parse()
	jar, _ := cookiejar.New(nil)
	hc := &http.Client{Jar: jar}
	b, _ := json.Marshal(map[string]string{"pin": *pin, "name": *name})
	req, _ := http.NewRequest("POST", *base+"/api/login", bytes.NewReader(b))
	req.Header.Set("Origin", *base)
	req.Header.Set("Content-Type", "application/json")
	resp, err := hc.Do(req)
	if err != nil || resp.StatusCode != 200 {
		panic(fmt.Sprint("login ", err, resp.StatusCode))
	}
	h := http.Header{}
	h.Set("Origin", *base)
	var ck []string
	for _, c := range jar.Cookies(req.URL) {
		ck = append(ck, c.Name+"="+c.Value)
	}
	h.Set("Cookie", strings.Join(ck, "; "))
	c, err := ws.Dial(context.Background(), "ws"+strings.TrimPrefix(*base, "http")+"/ws/view?id="+*id, ws.DialOptions{Header: h})
	if err != nil {
		panic(err)
	}
	start, _ := json.Marshal(map[string]any{"type": "start", "monitor": -1, "quality": *q, "join": true})
	c.WriteMessage(ws.OpText, start)
	end := time.Now().Add(time.Duration(*secs) * time.Second)
	var n, bytesIn int
	for time.Now().Before(end) {
		c.SetReadDeadline(end)
		op, d, err := c.ReadMessage()
		if err != nil {
			break
		}
		if op == ws.OpBinary {
			n++
			bytesIn += len(d)
		}
	}
	fmt.Printf("%s: %d frames, %.0f kb/s\n", *id, n, float64(bytesIn)*8/1000/float64(*secs))
}
