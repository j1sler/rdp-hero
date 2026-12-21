#!/usr/bin/env bash
# SSH test target inside WSL, run as root. A separate sshd on port 2222 that only
# runs while the lab is started; nothing is enabled at boot.
#   LAB_SSH_PASS=... wsl-ssh.sh install
#   wsl-ssh.sh start | stop | status | remove
set -euo pipefail
conf=/etc/ssh/sshd_config_rdphero
pidfile=/run/sshd-rdphero.pid
user=labssh
# Comment field of the account in /etc/passwd: marks it as created by this script.
owner_mark=rdphero-lab

is_ours() { [ "$(getent passwd "$user" | cut -d: -f5)" = "$owner_mark" ]; }
# The pid file can outlive the daemon and its number can be reused: check that it is an sshd.
is_running() { [ -f "$pidfile" ] && [ "$(cat "/proc/$(cat "$pidfile")/comm" 2>/dev/null)" = sshd ]; }
stop_sshd() {
  if is_running; then kill "$(cat "$pidfile")"; echo "stopped"; else echo "not running"; fi
  rm -f "$pidfile"
}

case "${1:-}" in
  install)
    # From the environment (WSLENV), not stdin: piping through Windows PowerShell can add a
    # byte-order mark or CRLF that silently becomes part of the password.
    password="${LAB_SSH_PASS:?LAB_SSH_PASS must be set}"
    if id "$user" >/dev/null 2>&1 && ! is_ours; then
      echo "A user named $user already exists and is not the lab's. Not touching it." >&2; exit 3
    fi
    if ! command -v sshd >/dev/null 2>&1; then
      apt-get update -qq
      DEBIAN_FRONTEND=noninteractive apt-get install -y -qq openssh-server >/dev/null
      # Installed only for the lab: do not listen on port 22 or start at boot.
      systemctl disable --now ssh.socket ssh.service >/dev/null 2>&1 || true
    fi
    ssh-keygen -A >/dev/null
    id "$user" >/dev/null 2>&1 || useradd --create-home --shell /bin/bash --comment "$owner_mark" "$user"
    echo "$user:$password" | chpasswd
    cat > "$conf" <<EOF
# RDP Hero lab SSH target. Started by lab/start-lab.ps1 only.
Port 2222
# Loopback only: Windows reaches it as localhost:2222, other machines do not.
ListenAddress 127.0.0.1
PidFile $pidfile
PasswordAuthentication yes
KbdInteractiveAuthentication yes
PermitRootLogin no
AllowUsers $user
UsePAM yes
PrintMotd no
Subsystem sftp internal-sftp
EOF
    mkdir -p /run/sshd
    sshd -t -f "$conf"
    echo "installed"
    ;;
  start)
    mkdir -p /run/sshd
    # A config or daemon from an older version may still listen on every interface: fix and restart.
    sed -i '/^[[:space:]]*ListenAddress/Id' "$conf"
    echo 'ListenAddress 127.0.0.1' >> "$conf"
    stop_sshd >/dev/null
    for _ in 1 2 3 4 5 6 7 8 9 10; do ss -ltnH 'sport = :2222' | grep -q . || break; sleep 0.2; done
    /usr/sbin/sshd -f "$conf"
    echo "started"
    ;;
  stop)
    stop_sshd
    ;;
  remove)
    stop_sshd >/dev/null
    if id "$user" >/dev/null 2>&1; then
      if is_ours; then userdel -r "$user" 2>/dev/null
      else echo "kept user $user: not created by the lab"; fi
    fi
    rm -f "$conf"
    echo "removed"
    ;;
  status)
    if is_running; then echo "running"; else echo "stopped"; fi
    ;;
  *) echo "usage: $0 install|start|stop|status|remove" >&2; exit 2 ;;
esac
