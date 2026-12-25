#!/bin/sh
set -eu
cd /opt/obstacle-live
test "$(id -u)" = 0
test "$#" = 1
echo "$1" | grep -Eq '^[0-9a-f]{64}$'
test -f acme/live/live.snowbaby-sports.online/fullchain.pem
unit=/etc/systemd/system/obstacle-live.service
test ! -e "$unit"
test ! -e /var/lib/obstacle-live
test -z "$(ss -H -ltn 'sport = :8443')"
archive=node-v24.16.0-linux-x64.tar.xz
if ! test -f "$archive"; then
  curl -fsSL --max-time 100 "https://nodejs.org/dist/v24.16.0/$archive" -o runtime.tmp
  mv runtime.tmp "$archive"
fi
echo "d804845d34eddc21dc1092b519d643ef40b1f58ec5dec5c22b1f4bd8fabde6c9  $archive" | sha256sum -c -
tar -xJf "$archive" --strip-components=2 node-v24.16.0-linux-x64/bin/node
./node -v
cat > obstacle-live.service <<EOF
[Unit]
Description=Obstacle Timer Live
After=network.target
[Service]
DynamicUser=yes
StateDirectory=obstacle-live
WorkingDirectory=/opt/obstacle-live
ExecStart=/opt/obstacle-live/node deploy/live/server.mjs
LoadCredential=privkey.pem:/opt/obstacle-live/acme/live/live.snowbaby-sports.online/privkey.pem
LoadCredential=fullchain.pem:/opt/obstacle-live/acme/live/live.snowbaby-sports.online/fullchain.pem
Environment=PUBLISH_HASH=$1
NoNewPrivileges=yes
PrivateTmp=yes
ProtectHome=yes
ProtectSystem=strict
PrivateDevices=yes
MemoryMax=160M
CPUQuota=35%
TasksMax=48
Restart=on-failure
RestartSec=10
[Install]
WantedBy=multi-user.target
EOF
install -m 0644 obstacle-live.service "$unit"
systemctl enable --now obstacle-live.service