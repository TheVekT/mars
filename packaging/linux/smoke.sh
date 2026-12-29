#!/bin/bash
set -euo pipefail

deb=$1
check=artifacts/deb-smoke
mkdir -p "$check"
dpkg-deb --raw-extract "$deb" "$check"
test "$(dpkg-deb --field "$deb" Package)" = mars
test "$(dpkg-deb --field "$deb" Architecture)" = amd64
test "$(dpkg-deb --field "$deb" Conflicts)" = mars-remote-system
test -z "$(dpkg-deb --field "$deb" Replaces)"
test "$(dpkg-deb --field "$deb" Version)" = "${MARS_VERSION/-/\~}"
test "$(readlink "$check/usr/bin/mars")" = /opt/mars/mars
unit="$check/usr/lib/systemd/system/marsdaemon.service"
grep -qx 'ExecStart=/opt/mars/Mars.Daemon' "$unit"
grep -qx 'StateDirectory=mars' "$unit"
test ! -e "$check/var/lib/mars"
for hook in postinst prerm postrm; do
    test -x "$check/DEBIAN/$hook"
    sh -n "$check/DEBIAN/$hook"
done
app="$check/opt/mars"
test -x "$app/Mars.Daemon"
test -x "$app/Mars App"
"$app/mars" --help >/dev/null
"$app/python-runtime/linux/bin/python" -m pip check
"$app/python-runtime/linux/bin/python" -B -c 'import evdev'
"$app/python-runtime/linux/bin/python" -B "$app/mars-server/server.py" --dump-schema >/dev/null
