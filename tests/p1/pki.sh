#!/bin/sh
# Runs in an isolated tmpfs. No CA key is mounted into an application.
set -eu
cd /pki
umask 077
openssl req -x509 -nodes -newkey rsa:2048 -subj /CN=lab-ca -days 1 -keyout ca.key -out ca.crt 2>/dev/null
chmod 644 ca.crt
for role in api relay adapter order generic; do
    mkdir "$role"
    cd "$role"
    case "$role" in
      api) extensions="subjectAltName=DNS:api";;
      relay) extensions="subjectAltName=DNS:lab";;
      *) extensions="extendedKeyUsage=clientAuth";;
    esac
    echo "$extensions" > ext
    openssl req -nodes -newkey rsa:2048 -subj "/CN=$role" -keyout tls.key -out request 2>/dev/null
    openssl x509 -req -in request -CA ../ca.crt -CAkey ../ca.key -CAcreateserial -days 1 -extfile ext -out tls.crt
    cp ../ca.crt .
    cd ..
done
rm ca.key
