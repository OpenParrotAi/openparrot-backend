#!/usr/bin/env python3
"""Install pinned, SHA-256-verified publication scanners on Linux x86_64."""
import argparse
import hashlib
import io
from pathlib import Path
import platform
import tarfile
import urllib.request

TOOLS={
 'gitleaks':('https://github.com/gitleaks/gitleaks/releases/download/v8.30.1/gitleaks_8.30.1_linux_x64.tar.gz','551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb'),
 'trivy':('https://github.com/aquasecurity/trivy/releases/download/v0.77.0/trivy_0.77.0_Linux-64bit.tar.gz','c9504e6ff8184b91e8e7266c84ad8538f76347f1e5488e07cb083855883cd9a6'),
}


def install(name,destination):
    if platform.system()!='Linux' or platform.machine() not in ('x86_64','AMD64'):
        raise SystemExit('Scanner installer supports Linux x86_64 only')
    url,digest=TOOLS[name]
    with urllib.request.urlopen(url,timeout=120) as response: data=response.read()
    if hashlib.sha256(data).hexdigest()!=digest: raise SystemExit('Scanner archive checksum mismatch')
    with tarfile.open(fileobj=io.BytesIO(data),mode='r:gz') as archive:
        member=archive.getmember(name)
        if not member.isfile(): raise SystemExit('Scanner binary must be a regular file')
        target=Path(destination)/name;target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(archive.extractfile(member).read());target.chmod(0o755)


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('tool',choices=TOOLS)
    parser.add_argument('--destination',required=True)
    args=parser.parse_args();install(args.tool,args.destination)
