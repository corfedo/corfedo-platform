#!/bin/bash
set -euo pipefail
exec 3<>/dev/tcp/127.0.0.1/${1:-8080}
printf 'GET /health/ready HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n' >&3
read -r -t 2 protocol status remainder <&3
[[ "$protocol" == HTTP/1.1 && "$status" == 200 ]]
