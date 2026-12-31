#!/usr/bin/env bash
# Only run in the disposable Debian guest. Never modify a developer machine.
set -euo pipefail
[[ "${RUNNER_OS:-}" == Linux && "${RUNNER_ARCH:-}" == X64 && "${HTTPS_PROXY:-}" == http://127.0.0.1:3128 ]]
case "$1" in
  build) packages=(make zip xz-utils gettext-base gh) ;;
  docker) packages=(make zip xz-utils socat) ;;
  tap) packages=(gettext-base gh) ;;
  *) exit 2 ;;
esac
# Use Debian's signed indexes through the guest HTTPS proxy.
list=$(mktemp --suffix=.list)
trap 'rm -f "$list"' EXIT
echo 'deb [signed-by=/usr/share/keyrings/debian-archive-keyring.gpg] https://deb.debian.org/debian trixie main' > "$list"
chmod 644 "$list"
apt=(sudo apt-get -o Acquire::https::Proxy="$HTTPS_PROXY" -o Acquire::Retries=3
     -o Dir::Etc::sourcelist="$list" -o Dir::Etc::sourceparts=-)
"${apt[@]}" update
"${apt[@]}" install -y --no-install-recommends "${packages[@]}"
sudo rm -rf /var/lib/apt/lists/*

if [[ $1 == docker ]]; then
  # The guest has no external NIC. Nested containers reach the same
  # allowlisted HTTPS proxy via the guest's own Docker bridge.
  gateway=$(docker network inspect bridge -f '{{(index .IPAM.Config 0).Gateway}}')
  socat TCP4-LISTEN:3128,bind="$gateway",reuseaddr,fork TCP4:127.0.0.1:3128 </dev/null >"$RUNNER_TEMP/docker-proxy.log" 2>&1 &
  mkdir -p "$HOME/.docker"
  jq -n --arg url "http://$gateway:3128" '{proxies:{default:{httpsProxy:$url,httpProxy:$url,noProxy:"localhost,127.0.0.1"}}}' > "$HOME/.docker/config.json"
  # Cache integration tests change HOME to simulate a clean machine.
  printf 'DOCKER_CONFIG=%s/.docker\n' "$HOME" >> "$GITHUB_ENV"
fi
