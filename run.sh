#!/usr/bin/env bash
# Starts all three SkyLane services (.NET 8) in the background, logging to logs/*.log.
# Stop them with ./stop.sh. `dotnet run` restores and builds on first run.
set -e
root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
mkdir -p "$root/logs"

if [ -z "$MOCULI_API_KEY" ]; then
  echo "MOCULI_API_KEY is not set - Moculi will reject this app's logs and heartbeats (401)."
  echo "Create a key in Moculi (Settings -> Environments and keys), then: export MOCULI_API_KEY=msk_..."
fi

(cd "$root/drone-fleet-service" && dotnet run > "$root/logs/drone-fleet-service.log" 2>&1 &)
(cd "$root/pricing-service" && dotnet run > "$root/logs/pricing-service.log" 2>&1 &)
(cd "$root/order-service" && dotnet run > "$root/logs/order-service.log" 2>&1 &)

echo "drone-fleet-service -> http://localhost:4001 (logs/drone-fleet-service.log)"
echo "pricing-service     -> http://localhost:4002 (logs/pricing-service.log)"
echo "order-service       -> http://localhost:4000 (logs/order-service.log)"
echo "Open http://localhost:4000 in your browser for the map."
echo "Stop all three with: ./stop.sh"
