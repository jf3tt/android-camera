package main

import (
	"archive/zip"
	"bytes"
	"crypto/sha256"
	_ "embed"
	"errors"
	"fmt"
	"io"
	"log"
	"os"
	"path/filepath"
	"strings"
)

// The official scrcpy-win64-v5.0.1.zip, downloaded beside the sources as
// scrcpy.zip by scripts/fetch-scrcpy.sh or scripts/fetch-scrcpy.ps1.
//
//go:embed scrcpy.zip
var bundle []byte

const scrcpyVersion = "5.0.1"

// Files the application needs from the bundle.
var requiredFiles = []string{"scrcpy.exe", "scrcpy-server", "adb.exe"}

// runtimeDir extracts the bundle once into a directory named after its hash.
// The directory is published with a single rename, so if it exists it is
// complete, and a changed bundle can never be mistaken for the old one.
func runtimeDir(base string) (string, error) {
	sum := sha256.Sum256(bundle)
	name := fmt.Sprintf("scrcpy-%s-%x", scrcpyVersion, sum[:6])
	dest := filepath.Join(base, name)
	if _, err := os.Stat(dest); err == nil {
		return dest, nil
	}
	tmp, err := os.MkdirTemp(base, "extract-")
	if err != nil {
		return "", err
	}
	defer os.RemoveAll(tmp)
	if err := unpack(bundle, tmp); err != nil {
		return "", fmt.Errorf("scrcpy.zip: %w", err)
	}
	if err := os.Rename(tmp, dest); err != nil {
		// Another instance may have won the race; its copy is just as good.
		if _, statErr := os.Stat(dest); statErr != nil {
			return "", err
		}
	}
	removeStale(base, "scrcpy-", name)
	return dest, nil
}

// unpack flattens the archive (scrcpy ships everything in one top-level folder).
func unpack(data []byte, dir string) error {
	z, err := zip.NewReader(bytes.NewReader(data), int64(len(data)))
	if err != nil {
		return err
	}
	seen := map[string]bool{}
	for _, f := range z.File {
		if f.FileInfo().IsDir() {
			continue
		}
		name := filepath.Base(filepath.FromSlash(f.Name))
		if !filepath.IsLocal(name) {
			return fmt.Errorf("invalid path %q", f.Name)
		}
		key := strings.ToLower(name)
		if seen[key] {
			return fmt.Errorf("duplicate file %q", name)
		}
		seen[key] = true
		if err := extract(f, filepath.Join(dir, name)); err != nil {
			return err
		}
	}
	for _, name := range requiredFiles {
		if !seen[name] {
			return fmt.Errorf("%s is missing", name)
		}
	}
	return nil
}

func extract(f *zip.File, path string) error {
	r, err := f.Open()
	if err != nil {
		return err
	}
	defer r.Close()
	w, err := os.OpenFile(path, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0o600)
	if err != nil {
		return err
	}
	_, err = io.Copy(w, r)
	return errors.Join(err, w.Close())
}

// removeStale deletes old versions with the given prefix. A directory still in
// use (for example by a running adb server) cannot be renamed on Windows, so it
// is skipped and retried on a later launch; renaming first means a partially
// deleted directory never keeps a valid-looking name.
func removeStale(base, prefix, keep string) {
	entries, err := os.ReadDir(base)
	if err != nil {
		return
	}
	for _, e := range entries {
		name := e.Name()
		if name == keep || !e.IsDir() || !(strings.HasPrefix(name, prefix) || strings.HasPrefix(name, "stale-")) {
			continue
		}
		old := filepath.Join(base, name)
		if !strings.HasPrefix(name, "stale-") {
			trash, err := os.MkdirTemp(base, "stale-")
			if err != nil {
				continue
			}
			os.Remove(trash)
			if err := os.Rename(old, trash); err != nil {
				continue
			}
			old = trash
		}
		if err := os.RemoveAll(old); err != nil {
			log.Printf("cleanup %s: %v", old, err)
		}
	}
}
