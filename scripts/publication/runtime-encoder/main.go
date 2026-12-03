// Runtime encoder preserves input bytes and fixes only their gzip representation.
package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"runtime"
	"runtime/debug"
	"time"

	"github.com/klauspost/compress/gzip"
)

const maxInput = 64 * 1024 * 1024

func encode(dst io.Writer, src io.Reader, limit int64) error {
	w, err := gzip.NewWriterLevel(dst, 6)
	if err != nil {
		return err
	}
	w.ModTime = time.Unix(0, 0)
	w.OS = 255
	n, err := io.Copy(w, io.LimitReader(src, limit+1))
	if err != nil {
		return err
	}
	if n > limit {
		return errors.New("input exceeds encoding limit")
	}
	return w.Close()
}

func describe() map[string]any {
	v := map[string]any{"go": runtime.Version(), "module": "", "version": "", "level": 6, "mtime": 0}
	if info, ok := debug.ReadBuildInfo(); ok {
		for _, dep := range info.Deps {
			if dep.Path == "github.com/klauspost/compress" && dep.Replace == nil {
				v["module"], v["version"] = dep.Path, dep.Version
			}
		}
	}
	return v
}

func main() {
	if len(os.Args) == 2 && os.Args[1] == "--describe" {
		if err := json.NewEncoder(os.Stdout).Encode(describe()); err != nil {
			os.Exit(1)
		}
		return
	}
	if len(os.Args) != 1 {
		fmt.Fprintln(os.Stderr, "only stdin encoding or --describe is supported")
		os.Exit(2)
	}
	if err := encode(os.Stdout, os.Stdin, maxInput); err != nil {
		fmt.Fprintln(os.Stderr, "runtime encoding failed")
		os.Exit(1)
	}
}
