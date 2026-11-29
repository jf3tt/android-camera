package main

import (
	"crypto/sha256"
	_ "embed"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"

	"golang.org/x/sys/windows/registry"
)

// The DirectShow source filter that implements the virtual camera (x64): softcam
// with third_party/softcam/softcam.patch.
//
//go:embed AndroidUSB.dll
var filter []byte

const (
	filterCLSID = "{0BAF4DC7-17D2-4CF1-9571-358EB472BC9E}"
	// CLSID_VideoInputDeviceCategory: applications enumerate cameras here.
	videoInputCategory = "{860BB310-5D01-11D0-BD3B-00A0C911CE86}"

	classKey    = `Software\Classes\CLSID\` + filterCLSID
	serverKey   = classKey + `\InprocServer32`
	instanceKey = `Software\Classes\CLSID\` + videoInputCategory + `\Instance\` + filterCLSID
)

// installFilter writes the DLL under a name derived from its contents (so a
// copy already loaded by Zoom or a browser is never overwritten) and registers
// it for the current user. Only 64-bit applications see the camera, because
// only a 64-bit build of the filter is shipped.
func installFilter(base string) (string, error) {
	sum := sha256.Sum256(filter)
	name := filepath.Join(base, fmt.Sprintf("AndroidUSB-%x.dll", sum[:8]))
	if data, err := os.ReadFile(name); err != nil || sha256.Sum256(data) != sum {
		if err := writeFileAtomic(name, filter); err != nil {
			return "", err
		}
	}
	if err := register(name); err != nil {
		return "", err
	}
	removeOldFilters(base, name)
	return name, nil
}

func register(dll string) error {
	for _, v := range []struct{ key, name, value string }{
		{serverKey, "", dll},
		{serverKey, "ThreadingModel", "Both"},
		{classKey, "", appTitle},
		{instanceKey, "CLSID", filterCLSID},
		{instanceKey, "FriendlyName", appTitle},
	} {
		if err := setString(v.key, v.name, v.value); err != nil {
			return fmt.Errorf("registry %s: %w", v.key, err)
		}
	}
	return nil
}

// setString writes a value only when it differs, so normal launches leave the registry untouched.
func setString(path, name, value string) error {
	k, _, err := registry.CreateKey(registry.CURRENT_USER, path, registry.QUERY_VALUE|registry.SET_VALUE)
	if err != nil {
		return err
	}
	defer k.Close()
	if cur, _, err := k.GetStringValue(name); err == nil && cur == value {
		return nil
	}
	return k.SetStringValue(name, value)
}

// unregister removes the camera from the system and deletes the DLLs that are not in use.
func unregister(base string) error {
	var errs []error
	for _, key := range []string{instanceKey, serverKey, classKey} {
		if err := registry.DeleteKey(registry.CURRENT_USER, key); err != nil && !errors.Is(err, registry.ErrNotExist) {
			errs = append(errs, fmt.Errorf("registry %s: %w", key, err))
		}
	}
	removeOldFilters(base, "")
	return errors.Join(errs...)
}

func removeOldFilters(base, keep string) {
	matches, _ := filepath.Glob(filepath.Join(base, "AndroidUSB-*.dll"))
	for _, m := range matches {
		if !strings.EqualFold(m, keep) {
			os.Remove(m) // fails harmlessly while another process has it loaded
		}
	}
}
