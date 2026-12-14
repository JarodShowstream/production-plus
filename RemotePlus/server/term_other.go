//go:build !windows

package main

import (
	"os"
	"os/exec"
)

// disableEcho hides typed characters (for password prompts) and returns a
// function that restores the terminal.
func disableEcho() func() {
	cmd := exec.Command("stty", "-echo")
	cmd.Stdin = os.Stdin
	if cmd.Run() != nil {
		return func() {}
	}
	return func() {
		c := exec.Command("stty", "echo")
		c.Stdin = os.Stdin
		c.Run()
	}
}
