set -eu
h=$(df -k .|tail -1|awk '{printf "%.0f",$4*1024}')
v=$(podman machine ssh 'df -k /'|tail -1|awk '{printf "%.0f",$4*1024}')
echo "$(date -u +%FT%TZ) $h $v $1" | tee -a "$R/checks"
test "$h" -gt "${2:-80500000000}" && test "$v" -gt 80500000000 || exit 3
