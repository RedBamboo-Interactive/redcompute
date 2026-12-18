#!/bin/sh
# Leaf Node for Linux. Use the terminal command in Leaf under Compute > Nodes > Add a node.
# That command verifies this script against the signed release and passes the verified archive details.
# This installer checks the archive before invoking Leaf Node's per-user installation.
# Pairing is a separate step. Use --keep-running-when-logged-out to enable systemd user lingering.
# --allow-leaf-transfer lets your Leaf install a receiving RedLeaf here when you transfer ownership to this machine.
# --domain leaf.example.com (a server with that DNS name pointing at it) also sets up HTTPS for a Leaf transferred
# here: Caddy in front of 127.0.0.1:18804, as RedLeaf's server provisioning does. It asks for sudo for that step only.
# LEAF_NODE_HOME can isolate a test installation from the user's normal Leaf Node data and startup.
set -eu

say() { printf 'leaf-node installer: %s\n' "$*" >&2; }
die() { say "$*"; exit 1; }

action=install
install_options=""
transfer_option=""
domain=""
data_root=""
archive_url=""
archive_sha=""
archive_size=""
while [ "$#" -gt 0 ]; do
  case "$1" in
    --uninstall) action=uninstall ;;
    --keep-running-when-logged-out) install_options="--keep-running-when-logged-out" ;;
    --allow-leaf-transfer|--disallow-leaf-transfer)
      [ -z "$transfer_option" ] || [ "$transfer_option" = "$1" ] || die "choose --allow-leaf-transfer or --disallow-leaf-transfer."
      transfer_option="$1" ;;
    --archive-url|--sha256|--size|--data-root|--domain)
      [ "$#" -ge 2 ] || die "missing value for $1."
      case "$1" in
        --archive-url) archive_url="$2" ;;
        --sha256) archive_sha="$2" ;;
        --size) archive_size="$2" ;;
        --data-root) [ -n "$2" ] || die "data root must be an absolute folder."; data_root="$2" ;;
        --domain) domain="$(printf '%s' "$2" | tr '[:upper:]' '[:lower:]')" ;;
      esac
      shift ;;
    *) die "unknown option '$1'." ;;
  esac
  shift
done

[ "$(id -u)" -ne 0 ] || die "run this as your own user, not as root: leaf-node installs into your home directory."
case "$(uname -s)/$(uname -m)" in
  Linux/x86_64) ;;
  *) die "this installer is for Linux on x86_64; this machine is $(uname -s)/$(uname -m)." ;;
esac

if [ -n "${LEAF_NODE_HOME:-}" ]; then
  programs="$LEAF_NODE_HOME/programs"
else
  programs="${XDG_DATA_HOME:-$HOME/.local/share}/leaf-node"
fi

# The installed agent, from current.json (empty when none is installed).
installed() {
  [ -f "$programs/current.json" ] || return 0
  folder="$(python3 -I -c 'import json,sys; print(json.load(open(sys.argv[1]))["path"])' "$programs/current.json" 2>/dev/null)" || return 0
  [ -x "$folder/leaf-node" ] && printf '%s\n' "$folder/leaf-node"
  return 0
}

# The DNS name rule of RedLeaf's server provisioning (provision-server.sh valid_hostname).
valid_hostname() {
  case "$1" in ""|*[!0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ.-]*) return 1 ;; esac
  [ "${#1}" -le 253 ] &&
    printf '%s\n' "$1" | grep -Eq '^[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+$'
}

# The name must already resolve to this server (provision-server.sh check_public_dns); HTTPS proves the route later.
check_public_dns() {
  answers=$(getent ahosts "$domain" | awk '$2 == "STREAM" {print $1}' | sort -u)
  [ -n "$answers" ] || die "$domain does not resolve yet. Set an A record for $domain to this server's public IPv4 address, then run this again."
  if ! ip -j address show scope global | python3 -I -c '
import ipaddress
import json
import sys

def public(addresses):
    return {address for value in addresses
            if (address := ipaddress.ip_address(value)).is_global and not address.is_multicast}

local = public(info["local"] for link in json.load(sys.stdin)
               for info in link.get("addr_info", ()) if "local" in info)
# Only global answers say anything about the public route: a hosts-file loopback (127.0.1.1 for the own
# hostname of this machine) or a link-local answer is ignored, and with none left HTTPS proves the route later.
resolved = public(value.split("%")[0] for value in sys.argv[1].split())
for version in (4, 6):
    own = {address for address in local if address.version == version}
    if own and any(address.version == version and address not in own for address in resolved):
        sys.exit(1)
' "$answers"; then
    die "$domain resolves to an address that does not match this server. Point its A record (and AAAA only if public IPv6 reaches this server) here."
  fi
}

# Caddy in front of the receiver's loopback port, exactly as RedLeaf's provision-server.sh renders it, so a Leaf
# transferred here answers https://<domain>/ and that script's --repair-public-origin still recognizes the file.
# Runs as root through sudo; never enables a firewall that is off, only opens 80 and 443 in one that is on.
setup_https() {
  sudo sh -s -- "$domain" <<'ROOT'
set -eu
fail() { printf 'leaf-node installer: %s\n' "$*" >&2; exit 1; }
hostname=$1
[ "$(id -u)" -eq 0 ] || fail "the HTTPS step needs root."
managed='# Managed by RedLeaf server provisioning.'
render_caddyfile() {
  cat <<CADDY
$managed
$1 {
	reverse_proxy 127.0.0.1:18804 {
		header_up -Cf-*
		header_up -Forwarded
		header_up -X-Original-For
		header_up -X-Original-Proto
	}
}
CADDY
}
if [ -e /etc/caddy/Caddyfile ]; then
  grep -Fxq "$managed" /etc/caddy/Caddyfile || fail "the existing /etc/caddy/Caddyfile belongs to another setup; nothing was changed."
  grep -Fxq "$hostname {" /etc/caddy/Caddyfile || fail "the existing HTTPS configuration names a different host; nothing was changed."
fi
umask 077
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export DEBIAN_FRONTEND=noninteractive
render_caddyfile "$hostname" >"$work/Caddyfile"
chmod 0644 "$work/Caddyfile"
if ! dpkg-query -W -f='${Status}' caddy 2>/dev/null | grep -q 'ok installed'; then
  apt-get update
  # Hold the service until its intended proxy is ready, and seed the owned config before apt.
  systemctl mask caddy.service
  install -d -m 0755 /etc/caddy
  install -m 0644 "$work/Caddyfile" /etc/caddy/Caddyfile
  if ! apt-get install -y --no-install-recommends -o Dpkg::Options::=--force-confold caddy; then
    systemctl unmask caddy.service
    fail "could not install the HTTPS proxy (caddy)."
  fi
  systemctl unmask caddy.service
elif [ "$(systemctl is-enabled caddy.service 2>/dev/null || true)" = masked ]; then
  systemctl unmask caddy.service
fi
caddy validate --config "$work/Caddyfile" --adapter caddyfile >/dev/null 2>&1 || fail "Caddy refused the configuration."
changed=false
if ! cmp -s "$work/Caddyfile" /etc/caddy/Caddyfile; then
  install -m 0644 "$work/Caddyfile" /etc/caddy/Caddyfile
  changed=true
fi
if command -v ufw >/dev/null 2>&1 && LC_ALL=C ufw status | grep -q '^Status: active'; then
  ufw allow 80/tcp comment 'RedLeaf Caddy HTTP'
  ufw allow 443/tcp comment 'RedLeaf Caddy HTTPS'
fi
systemctl enable --now caddy.service
[ "$changed" = false ] || systemctl reload caddy.service
# A publicly trusted certificate for the name, checked locally. Nothing listens behind it until a Leaf is transferred
# here, so any HTTP answer (502 included) proves the certificate.
for attempt in $(seq 1 30); do
  if curl --noproxy '*' --silent --output /dev/null --max-time 5 --resolve "$hostname:443:127.0.0.1" "https://$hostname/"; then
    exit 0
  fi
  sleep 2
done
fail "Caddy could not get a trusted HTTPS certificate for $hostname. Check that inbound TCP 80 and 443 reach this server, then run this again."
ROOT
}

if [ "$action" = uninstall ]; then
  agent="$(installed)"
  [ -n "$agent" ] || { say "leaf-node is not installed."; exit 0; }
  exec "$agent" uninstall
fi

case "$archive_url" in https://*) ;; *) die "copy the install command from Leaf to supply the verified HTTPS archive." ;; esac
case "$archive_sha" in ''|*[!0-9a-f]*) die "invalid archive hash." ;; esac
[ "${#archive_sha}" -eq 64 ] || die "invalid archive hash."
case "$archive_size" in ''|*[!0-9]*|0) die "invalid archive size." ;; esac

for tool in curl tar sha256sum python3 mktemp; do
  command -v "$tool" >/dev/null 2>&1 || die "'$tool' is required and was not found."
done

if [ -n "$domain" ]; then
  valid_hostname "$domain" || die "enter a DNS name such as leaf.example.com for --domain."
  [ -r /etc/os-release ] || die "--domain needs Ubuntu or Debian."
  os_id="$(. /etc/os-release && printf '%s' "${ID:-}")"
  case "$os_id" in ubuntu|debian) ;; *) die "--domain sets up HTTPS on Ubuntu or Debian only; this is '$os_id'." ;; esac
  for tool in sudo getent ip; do
    command -v "$tool" >/dev/null 2>&1 || die "'$tool' is required for --domain and was not found."
  done
  check_public_dns
  # A server keeps running when nobody is logged in; the receiving RedLeaf needs it too.
  install_options="--keep-running-when-logged-out"
fi

work_parent="${TMPDIR:-/tmp}"
if [ -n "$data_root" ]; then
  case "$data_root" in
    /) die "data root must be inside a local volume." ;;
    /*) work_parent="$(dirname -- "$data_root")" ;;
    *) die "data root must be an absolute local folder." ;;
  esac
fi
work="$(mktemp -d "$work_parent/leaf-node-install.XXXXXXXX")"
trap 'rm -rf "$work"' EXIT INT TERM

say "downloading Leaf Node..."
curl -fsSL --proto '=https' --tlsv1.2 --retry 3 -o "$work/leaf-node-linux-x64.tar.gz" "$archive_url" \
  || die "could not download Leaf Node."
[ "$(wc -c < "$work/leaf-node-linux-x64.tar.gz" | tr -d ' ')" = "$archive_size" ] \
  && [ "$(sha256sum "$work/leaf-node-linux-x64.tar.gz" | cut -d' ' -f1)" = "$archive_sha" ] \
  || die "the download does not match the release manifest; nothing was installed."
mkdir "$work/leaf-node"
tar -xzf "$work/leaf-node-linux-x64.tar.gz" -C "$work/leaf-node" --no-same-owner \
  || die "the download is not a leaf-node archive."
[ -x "$work/leaf-node/leaf-node" ] || die "the archive has no leaf-node executable."

say "installing (an installed leaf-node is stopped and upgraded)..."
set --
[ -z "$install_options" ] || set -- "$@" "$install_options"
[ -z "$transfer_option" ] || set -- "$@" "$transfer_option"
[ -z "$domain" ] || set -- "$@" --domain "$domain"
[ -z "$data_root" ] || set -- "$@" --data-root "$data_root"
"$work/leaf-node/leaf-node" install "$@"

if [ -n "$domain" ]; then
  say "setting up HTTPS for $domain (sudo asks for your password)..."
  setup_https || die "HTTPS is not ready for $domain; Leaf Node is installed. Fix the cause above and run this again."
  say "https://$domain is ready for a Leaf transferred to this machine."
fi

shim="$HOME/.local/bin/leaf-node"
[ -z "${LEAF_NODE_HOME:-}" ] || shim="$LEAF_NODE_HOME/bin/leaf-node"
say "done. Pair this machine with the code from Leaf (Compute > Nodes > Add a node):"
say "  $shim pair --server https://<leaf address> --code <code>"
