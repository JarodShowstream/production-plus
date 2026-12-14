package main

import (
	"bufio"
	"bytes"
	"errors"
	"flag"
	"fmt"
	"os"
	"strings"
)

var stdin = bufio.NewReader(os.Stdin)

func prompt(q, def string) string {
	if def != "" {
		fmt.Printf("%s [%s]: ", q, def)
	} else {
		fmt.Printf("%s: ", q)
	}
	line, _ := stdin.ReadString('\n')
	line = strings.TrimSpace(line)
	if line == "" {
		return def
	}
	return line
}

func yes(q string, def bool) bool {
	d := "y/N"
	if def {
		d = "Y/n"
	}
	a := strings.ToLower(prompt(q+" ("+d+")", ""))
	if a == "" {
		return def
	}
	return strings.HasPrefix(a, "y")
}

func promptPassword(q string) string {
	fmt.Printf("%s: ", q)
	restore := disableEcho()
	line, _ := stdin.ReadString('\n')
	restore()
	fmt.Println()
	return strings.TrimRight(line, "\r\n")
}

func newPassword() (string, error) {
	for i := 0; i < 3; i++ {
		p1 := promptPassword("Password (min 10 characters)")
		if len(p1) < 10 {
			fmt.Println("  Too short.")
			continue
		}
		if p2 := promptPassword("Repeat password"); p1 != p2 {
			fmt.Println("  Passwords don't match.")
			continue
		}
		return hashPassword(p1)
	}
	return "", errors.New("no password set")
}

func cmdInit(args []string, defCfg string) {
	fset := flag.NewFlagSet("init", flag.ExitOnError)
	cfgPath := fset.String("config", defCfg, "config file to write")
	pinFlag := fset.String("pin", "", "team PIN (non-interactive setup)")
	plain := fset.Bool("plain", false, "with -pin: plain HTTP on :8080 for LAN testing instead of behind Caddy")
	fset.Parse(args)
	if *pinFlag != "" { // non-interactive (used by install-server.ps1)
		cfg := &Config{AgentToken: randToken(32), Listen: "127.0.0.1:8080", BehindProxy: true}
		if *plain {
			cfg.Listen, cfg.BehindProxy = ":8080", false
		}
		h, err := hashPIN(*pinFlag)
		must(err)
		cfg.Pin = h
		must(saveConfig(*cfgPath, cfg))
		fmt.Println("Wrote", *cfgPath)
		fmt.Println("Agent token (for the show machines):")
		fmt.Println("  " + cfg.AgentToken)
		return
	}
	if _, err := os.Stat(*cfgPath); err == nil {
		if !yes(*cfgPath+" already exists. Overwrite it", false) {
			return
		}
	}
	fmt.Println("Remote+ - server setup")
	fmt.Println()
	cfg := &Config{AgentToken: randToken(32), SessionHours: 24}
	fmt.Println("How will phones and laptops reach this server?")
	fmt.Println("  1) Through Caddy (or Cloudflare Tunnel) on this PC for HTTPS  - recommended")
	fmt.Println("  2) Directly, using my own certificate files")
	fmt.Println("  3) Plain HTTP on the shop LAN only (testing)")
	switch prompt("Choice", "1") {
	case "2":
		cfg.Listen = prompt("Listen address", ":443")
		cfg.TLSCert = prompt("Certificate file (PEM, full chain)", "")
		cfg.TLSKey = prompt("Private key file (PEM)", "")
	case "3":
		cfg.Listen = prompt("Listen address", ":8080")
	default:
		cfg.Listen = prompt("Listen address (Caddy forwards to this)", "127.0.0.1:8080")
		cfg.BehindProxy = true
	}
	fmt.Println()
	for {
		pin := promptPassword("Team PIN (6-12 digits)")
		h, err := hashPIN(pin)
		if err != nil {
			fmt.Println(" ", err)
			continue
		}
		cfg.Pin = h
		break
	}
	if err := saveConfig(*cfgPath, cfg); err != nil {
		fmt.Println("Could not write config:", err)
		os.Exit(1)
	}
	fmt.Println()
	fmt.Println("Wrote", *cfgPath)
	fmt.Println()
	fmt.Println("Agent token (goes in each show machine's agent.json - keep it secret):")
	fmt.Println("  " + cfg.AgentToken)
	fmt.Println()
	fmt.Println("Change the PIN later with:  RemotePlusServer pin <digits>")
}

func hashPIN(pin string) (string, error) {
	pin = strings.TrimSpace(pin)
	if len(pin) < 6 || len(pin) > 12 || strings.Trim(pin, "0123456789") != "" {
		return "", errors.New("PIN must be 6-12 digits")
	}
	return hashPassword(pin)
}

// cmdRotateToken issues a new agent token. Laptops with the old one are
// refused (and keep retrying quietly) until they get the new token.
func cmdRotateToken(args []string, defCfg string) {
	fset := flag.NewFlagSet("rotate-token", flag.ExitOnError)
	cfgPath := fset.String("config", defCfg, "config file")
	fset.Parse(args)
	cfg, err := loadConfigLoose(*cfgPath)
	must(err)
	cfg.AgentToken = randToken(32)
	must(saveConfig(*cfgPath, cfg))
	fmt.Println("New agent token (restart the server to apply; laptops need it in their token file):")
	fmt.Println("  " + cfg.AgentToken)
}

func cmdPin(args []string, defCfg string) {
	if len(args) == 0 || strings.HasPrefix(args[0], "-") {
		fmt.Println("usage: RemotePlusServer pin <digits> [-config server.json]")
		os.Exit(2)
	}
	fset := flag.NewFlagSet("pin", flag.ExitOnError)
	cfgPath := fset.String("config", defCfg, "config file")
	fset.Parse(args[1:])
	cfg, err := loadConfigLoose(*cfgPath)
	must(err)
	h, err := hashPIN(args[0])
	must(err)
	cfg.Pin = h
	must(saveConfig(*cfgPath, cfg))
	fmt.Println("PIN changed. Restart the server to apply (this signs everyone out).")
}

func printTOTP(u User) {
	fmt.Println()
	fmt.Println("2FA for " + u.Name + ": in your authenticator app choose 'enter a setup key' and type:")
	fmt.Println("  Account: Remote+ (" + u.Name + ")")
	fmt.Println("  Key:     " + u.TOTP)
	fmt.Println("  Type:    time-based, 6 digits")
	fmt.Println("(or paste this into a QR generator you trust: " + totpURI(u.Name, u.TOTP) + ")")
}

func cmdUser(args []string, defCfg string) {
	if len(args) == 0 || strings.HasPrefix(args[0], "-") {
		fmt.Println("usage: RemotePlusServer user <name> [-totp] [-no-totp] [-view] [-admin] [-delete] [-config server.json]")
		os.Exit(2)
	}
	name := strings.TrimSpace(args[0])
	fset := flag.NewFlagSet("user", flag.ExitOnError)
	cfgPath := fset.String("config", defCfg, "config file")
	totp := fset.Bool("totp", false, "turn on 2FA (new secret)")
	noTotp := fset.Bool("no-totp", false, "turn off 2FA")
	view := fset.Bool("view", false, "view-only account (can watch, cannot control)")
	admin := fset.Bool("admin", false, "full account (default for new users)")
	del := fset.Bool("delete", false, "remove the user")
	fset.Parse(args[1:])

	cfg, err := loadConfigLoose(*cfgPath)
	if err != nil {
		fmt.Println(err)
		os.Exit(1)
	}
	idx := -1
	for i, u := range cfg.Users {
		if strings.EqualFold(u.Name, name) {
			idx = i
		}
	}
	if *del {
		if idx < 0 {
			fmt.Println("No such user.")
			os.Exit(1)
		}
		cfg.Users = append(cfg.Users[:idx], cfg.Users[idx+1:]...)
		must(saveConfig(*cfgPath, cfg))
		fmt.Println("Removed", name, "- restart the server to apply.")
		return
	}
	var u User
	if idx >= 0 {
		u = cfg.Users[idx]
		fmt.Println("Updating", u.Name)
		if yes("Set a new password", false) {
			u.Hash, err = newPassword()
			must(err)
		}
	} else {
		u = User{Name: name, Role: "admin"}
		fmt.Println("Adding", name)
		u.Hash, err = newPassword()
		must(err)
		if !*noTotp && !*totp {
			*totp = yes("Turn on 2FA (authenticator app)", true)
		}
	}
	if *view {
		u.Role = "view"
	}
	if *admin {
		u.Role = "admin"
	}
	if *noTotp {
		u.TOTP = ""
	}
	if *totp {
		u.TOTP = newTOTPSecret()
	}
	if idx >= 0 {
		cfg.Users[idx] = u
	} else {
		cfg.Users = append(cfg.Users, u)
	}
	must(saveConfig(*cfgPath, cfg))
	fmt.Printf("Saved %s (role %s, 2FA %v). Restart the server to apply.\n", u.Name, u.Role, u.TOTP != "")
	if *totp {
		printTOTP(u)
	}
}

// loadConfigLoose reads server.json without the "must have users" checks.
func loadConfigLoose(path string) (*Config, error) {
	b, err := os.ReadFile(path)
	if err != nil {
		return nil, fmt.Errorf("can't read %s (run `RemotePlusServer init` first): %w", path, err)
	}
	b = bytes.TrimPrefix(b, []byte("\xef\xbb\xbf"))
	var c Config
	if err := jsonUnmarshal(b, &c); err != nil {
		return nil, err
	}
	return &c, nil
}

func must(err error) {
	if err != nil {
		fmt.Println(err)
		os.Exit(1)
	}
}
