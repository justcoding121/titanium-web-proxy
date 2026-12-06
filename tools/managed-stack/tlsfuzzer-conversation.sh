#!/bin/bash
set -eu
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq git
git clone --depth 1 https://github.com/tlsfuzzer/tlsfuzzer /tmp/tlsfuzzer
pip install --disable-pip-version-check -q -r /tmp/tlsfuzzer/requirements.txt
python /tmp/tlsfuzzer/scripts/test-tls13-conversation.py -h 127.0.0.1 -p 18443