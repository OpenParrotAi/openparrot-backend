package main

import (
	"bytes"
	stdgzip "compress/gzip"
	"io"
	"testing"
)

func TestEncodingPreservesBytesAndFixedHeader(t *testing.T) {
	input := bytes.Repeat([]byte("fixed runtime layer\x00"), 500)
	var a, b bytes.Buffer
	if err := encode(&a, bytes.NewReader(input), maxInput); err != nil {
		t.Fatal(err)
	}
	if err := encode(&b, bytes.NewReader(input), maxInput); err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(a.Bytes(), b.Bytes()) || !bytes.Equal(a.Bytes()[4:8], make([]byte, 4)) || a.Bytes()[9] != 255 {
		t.Fatal("non-deterministic encoding or timestamp/OS header")
	}
	r, err := stdgzip.NewReader(bytes.NewReader(a.Bytes()))
	if err != nil {
		t.Fatal(err)
	}
	decoded, err := io.ReadAll(r)
	if err != nil || !bytes.Equal(decoded, input) {
		t.Fatal("encoded input changed")
	}
	if err := r.Close(); err != nil {
		t.Fatal(err)
	}
}

func TestOversizedInputCannotSucceed(t *testing.T) {
	var output bytes.Buffer
	if err := encode(&output, bytes.NewReader([]byte("too large")), 2); err == nil {
		t.Fatal("oversized input accepted")
	}
}
