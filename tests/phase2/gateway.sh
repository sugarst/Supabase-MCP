#!/bin/sh
set -eu
export AIGW_DATA_HOME=/tmp/aigw-data
dir="$AIGW_DATA_HOME/envoy-versions/1.40.2/bin"
mkdir -p "$dir"
ln -sf /bin-envoy "$dir/envoy"
sed "s|__PUBLIC_JWKS__|$PUBLIC_KEYS|" /route.yaml >/tmp/config.yaml
exec /bin-aigw run /tmp/config.yaml
