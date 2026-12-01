#!/usr/bin/env bash
set -euo pipefail
umask 077
target_dir=$1
mkdir -p "$target_dir"
runtime=/tmp/lanbridge-lab-runtime
export LD_LIBRARY_PATH="$runtime/usr/lib/x86_64-linux-gnu:$runtime/lib/x86_64-linux-gnu"
openvpn="$runtime/usr/sbin/openvpn"
[ -x "$openvpn" ] || { echo "Run fetch-openvpn.sh first." >&2; exit 1; }

for name in lbw-a-gw lbw-a-device lbw-b-gw lbw-b-device; do
  if ip netns list | cut -d ' ' -f 1 | grep -Fxq "$name"; then
    echo "Existing lab namespace: $name" >&2
    exit 1
  fi
done
work=$(mktemp -d /tmp/lanbridge-l2.XXXXXXXX)
pids=()
names=()
hub_taps=()
cleanup() {
  for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || true; done
  wait || true
  for namespace in "${names[@]}"; do ip netns delete "$namespace" 2>/dev/null || true; done
  for tap in "${hub_taps[@]}"; do ip link delete "$tap" 2>/dev/null || true; done
}
trap cleanup EXIT
trap 'exit 0' INT TERM
cd "$work"
host_ip=$(ip -4 -o addr show dev eth0 | awk '{split($4, a, "/"); print a[1]; exit}')
test -n "$host_ip"
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -sha256 -subj /CN=LanBridge-Isolated-Lab \
  -keyout ca.key -out ca.crt > /dev/null 2>&1
printf '%s\n' 'keyUsage=digitalSignature,keyEncipherment' 'extendedKeyUsage=serverAuth' > server.usage
printf '%s\n' 'keyUsage=digitalSignature' 'extendedKeyUsage=clientAuth' > client.usage
for id in hub gw-a gw-b win-a win-b; do
  usage=client
  if [[ "$id" == hub ]]; then usage=server; fi
  openssl req -new -newkey rsa:2048 -nodes -subj "/CN=$id" -keyout "$id.key" -out "$id.csr" > /dev/null 2>&1
  openssl x509 -req -days 2 -sha256 -CA ca.crt -CAkey ca.key -CAcreateserial -in "$id.csr" \
    -out "$id.crt" -extfile "$usage.usage" > /dev/null 2>&1
done

cat >device.py <<'PYTHON'
import selectors
import socket
import sys

site, iface, logfile = sys.argv[1:]
sel = selectors.DefaultSelector()
tcp = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
tcp.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
tcp.bind(("", 15020))
tcp.listen()
sel.register(tcp, selectors.EVENT_READ, "tcp")
udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
udp.bind(("", 15021))
sel.register(udp, selectors.EVENT_READ, "udp")
packet = socket.socket(socket.AF_PACKET, socket.SOCK_RAW, socket.htons(3))
packet.bind((iface, 0))
sel.register(packet, selectors.EVENT_READ, "packet")

while True:
    for key, _ in sel.select():
        sock = key.fileobj
        if key.data == "tcp":
            client, _ = sock.accept()
            with client:
                client.sendall(("transport-ready:" + site).encode())
        elif key.data == "udp":
            data, sender = sock.recvfrom(4096)
            if data.startswith(b"LANBRIDGE-TEST-"):
                sock.sendto(site.encode() + b":" + data, sender)
        else:
            frame = sock.recv(16384)
            offset = frame.find(b"LANBRIDGE-TEST-")
            if frame[:6] == b"\xff" * 6 and offset >= 0:
                with open(logfile, "a", encoding="utf-8") as log:
                    print(frame[offset:].decode("ascii", "replace"), file=log)
PYTHON

site() {
  local id=$1 port=$2 lan=$3 uplink=$4
  local gateway=lbw-$id-gw device=lbw-$id-device hubtap=lbwh$id port_a=lbw${id}u port_b=lbw${id}w
  ip netns add "$gateway"
  names+=("$gateway")
  ip netns add "$device"
  names+=("$device")

  ip link add "$port_a" type veth peer name "$port_b"
  ip link set "$port_b" netns "$gateway"
  ip addr add "169.254.$uplink.1/30" dev "$port_a"
  ip link set "$port_a" up
  ip -n "$gateway" addr add "169.254.$uplink.2/30" dev "$port_b"
  ip -n "$gateway" link set lo up
  ip -n "$gateway" link set "$port_b" up
  ip -n "$gateway" route add "$host_ip/32" via "169.254.$uplink.1"

  ip link add "lbw${id}l" type veth peer name "lbw${id}p"
  ip link set "lbw${id}l" netns "$gateway"
  ip link set "lbw${id}p" netns "$device"
  ip -n "$gateway" link add lab-device-lan type bridge
  ip netns exec "$gateway" ip tuntap add lbtap mode tap
  ip -n "$gateway" link set "lbw${id}l" master lab-device-lan
  ip -n "$gateway" link set lbtap master lab-device-lan
  ip -n "$gateway" link set lbtap up
  ip -n "$gateway" link set "lbw${id}l" up
  ip -n "$gateway" link set lab-device-lan up
  ip -n "$device" link set lo up
  ip -n "$device" link set "lbw${id}p" up
  ip -n "$device" addr add "10.207.$lan.19/24" dev "lbw${id}p"

  ip netns exec "$device" python3 "$work/device.py" "$id" "lbw${id}p" "$target_dir/broadcast-$id.log" > "device-$id.log" 2>&1 &
  pids+=("$!")
  ip tuntap add "$hubtap" mode tap
  hub_taps+=("$hubtap")
  ip link set "$hubtap" up
  "$openvpn" --dev "$hubtap" --dev-type tap --disable-dco --mode server --tls-server --client-to-client \
    --proto tcp-server --local "$host_ip" --port "$port" --ca ca.crt --cert hub.crt --key hub.key --dh none \
    --remote-cert-tls client --keepalive 5 65 --verb 3 > "$target_dir/hub-$id.log" 2>&1 &
  pids+=("$!")
  ip netns exec "$gateway" "$openvpn" --client --dev lbtap --dev-type tap --disable-dco --proto tcp-client \
    --remote "$host_ip" "$port" --ca ca.crt --cert "gw-$id.crt" --key "gw-$id.key" \
    --remote-cert-tls server --verify-x509-name hub name --nobind --verb 3 > "$target_dir/gateway-$id.log" 2>&1 &
  pids+=("$!")

  {
    echo "client"
    echo "proto tcp-client"
    echo "dev tap"
    echo "remote $host_ip $port"
    echo "remote-cert-tls server"
    echo "verify-x509-name hub name"
    echo "nobind"
    echo '<ca>'; cat ca.crt; echo '</ca>'
    echo '<cert>'; cat "win-$id.crt"; echo '</cert>'
    echo '<key>'; cat "win-$id.key"; echo '</key>'
  } > "$target_dir/site-$id.ovpn"
}
site a 44681 50 160
site b 44682 51 161
for id in a b; do
  for ((attempt=0; attempt<30; attempt++)); do
    if grep -q 'Initialization Sequence Completed' "$target_dir/gateway-$id.log"; then break; fi
    sleep 1
  done
  grep -q 'Initialization Sequence Completed' "$target_dir/gateway-$id.log"
done
printf '%s\n' "$host_ip" > "$target_dir/ready"
echo "Two isolated L2 test sites are ready."
wait
