#!/usr/bin/env bash
# Creates the lab CA, its revocation list (CRL) and server certificates with OpenSSL (run inside WSL).
# The CA is name-constrained to lab.local and the lab addresses, so trusting it
# cannot vouch for any other site. Every certificate names a CRL location and
# setup-lab.ps1 installs that CRL into the Windows CA store, so schannel and the
# RDP client can finish their revocation check instead of failing with
# "revocation status unknown". Idempotent: up-to-date files are kept.
# Usage: LAB_PFX_PASS=... LAB_CRL_URL=http://crl.lab.local/lab-ca.crl make-lab-certs.sh /mnt/d/RdpHeroLab/certs
set -euo pipefail
out="${1:?output directory}"
: "${LAB_PFX_PASS:?LAB_PFX_PASS must be set}"
: "${LAB_CRL_URL:?LAB_CRL_URL must be set}"
mkdir -p "$out"
cd "$out"
umask 077

if [ ! -f ca.key ]; then
  openssl req -x509 -newkey rsa:3072 -sha256 -days 825 -nodes \
    -keyout ca.key -out ca.crt -subj "/CN=RDP Hero Lab CA (lab.local only)" \
    -addext "basicConstraints=critical,CA:TRUE,pathlen:0" \
    -addext "keyUsage=critical,keyCertSign,cRLSign" \
    -addext "nameConstraints=critical,permitted;DNS:lab.local,permitted;IP:10.77.0.0/255.255.255.0,permitted;IP:127.0.0.1/255.255.255.255"
fi

# Minimal CA database so OpenSSL can sign a CRL (no certificate is ever revoked).
touch index.txt
[ -f crlnumber ] || echo 1000 > crlnumber
cat > ca.cnf <<EOF
[ ca ]
default_ca = lab
[ lab ]
database = index.txt
crlnumber = crlnumber
default_md = sha256
default_crl_days = 825
EOF
openssl ca -config ca.cnf -gencrl -keyfile ca.key -cert ca.crt -out lab-ca.crl.pem 2>/dev/null
openssl crl -in lab-ca.crl.pem -outform DER -out lab-ca.crl

issue() {
  local name=$1 dns=$2 ip=$3
  if [ -f "$name.pfx" ] && openssl x509 -in "$name.crt" -noout -ext crlDistributionPoints 2>/dev/null | grep -qF "$LAB_CRL_URL"; then
    return
  fi
  openssl req -newkey rsa:2048 -nodes -keyout "$name.key" -out "$name.csr" -subj "/CN=$dns"
  printf '%s\n' \
    "subjectAltName=DNS:$dns,IP:$ip" \
    "extendedKeyUsage=serverAuth" \
    "keyUsage=critical,digitalSignature,keyEncipherment" \
    "basicConstraints=critical,CA:FALSE" \
    "crlDistributionPoints=URI:$LAB_CRL_URL" > "$name.ext"
  openssl x509 -req -in "$name.csr" -CA ca.crt -CAkey ca.key -CAcreateserial \
    -days 397 -sha256 -extfile "$name.ext" -out "$name.crt"
  openssl pkcs12 -export -inkey "$name.key" -in "$name.crt" -certfile ca.crt \
    -out "$name.pfx" -passout env:LAB_PFX_PASS
  rm -f "$name.csr" "$name.ext"
}

issue dc01 dc01.lab.local 10.77.0.10
issue srv01 srv01.lab.local 10.77.0.21
issue srv02 srv02.lab.local 10.77.0.22
issue passbolt passbolt.lab.local 127.0.0.1

cat passbolt.crt ca.crt > passbolt-fullchain.crt
cp ca.crt lab-ca.cer
openssl x509 -in ca.crt -noout -subject -fingerprint -sha256
