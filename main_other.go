//go:build !windows

package main

import (
	"fmt"
	"os"
)

// The application is Windows-only; the portable files build elsewhere so that
// their tests can run on any OS.
func main() {
	fmt.Fprintln(os.Stderr, "androidcamera runs on Windows only")
	os.Exit(1)
}
