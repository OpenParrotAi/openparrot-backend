#!/bin/sh
set -eu
case "${1:-}" in amd64|arm64) arch="$1" ;; *) echo "Unsupported runtime architecture" >&2; exit 1 ;; esac
test "$(dpkg --print-architecture)" = "$arch"
sources=/etc/apt/sources.list.d/ubuntu.sources
test -f "$sources"
sed -i 's#http://archive.ubuntu.com/#https://archive.ubuntu.com/#g; s#http://security.ubuntu.com/#https://security.ubuntu.com/#g; s#http://ports.ubuntu.com/#https://ports.ubuntu.com/#g' "$sources"
if grep -q '^URIs: http://' "$sources"; then echo "HTTPS package sources required" >&2; exit 1; fi
apt-get -o Acquire::Retries=0 update
cd /tmp/openparrot-apt-repair
apt-get -o Acquire::Retries=0 download apt=2.8.4ubuntu0.1 libapt-pkg6.0t64=2.8.4ubuntu0.1
sha256sum --strict -c "checksums.$arch"
dpkg -i "libapt-pkg6.0t64_2.8.4ubuntu0.1_${arch}.deb" "apt_2.8.4ubuntu0.1_${arch}.deb"
test "$(dpkg-query -W -f='${Version}' apt)" = 2.8.4ubuntu0.1
test "$(dpkg-query -W -f='${Version}' libapt-pkg6.0t64)" = 2.8.4ubuntu0.1
test -s /usr/share/doc/apt/copyright
test -s /usr/share/doc/libapt-pkg6.0t64/copyright
apt-get clean
# Remove only build caches and variable installation logs, retaining package
# state and upstream copyright files. Exporters normalize filesystem times.
rm -rf /var/lib/apt/lists/* /var/log/apt/*
rm -f /var/log/dpkg.log /var/cache/ldconfig/aux-cache
cd /
rm -rf /tmp/openparrot-apt-repair
