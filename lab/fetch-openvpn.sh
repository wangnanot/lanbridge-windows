#!/usr/bin/env bash
set -euo pipefail
mkdir -p /tmp/lanbridge-lab-runtime
cd /tmp/lanbridge-lab-runtime
apt-get download openvpn libpkcs11-helper1t64 libnl-genl-3-200 libnl-3-200 liblzo2-2
for package in ./*.deb; do dpkg-deb -x "$package" .; done
LD_LIBRARY_PATH="$PWD/usr/lib/x86_64-linux-gnu" ldd usr/sbin/openvpn
