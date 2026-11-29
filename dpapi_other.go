//go:build !windows

package main

import "errors"

// Credentials are never written in clear text: without DPAPI they are not saved at all.
var errNoDPAPI = errors.New("credential encryption is only available on Windows")

func protect([]byte) ([]byte, error)   { return nil, errNoDPAPI }
func unprotect([]byte) ([]byte, error) { return nil, errNoDPAPI }
