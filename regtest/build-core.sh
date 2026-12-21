#!/usr/bin/env bash
set -euo pipefail
# In a disposable Debian bookworm container with only the Core checkout mounted.
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y --no-install-recommends build-essential pkg-config libtool automake autoconf \
  libssl-dev libevent-dev libboost-system-dev libboost-filesystem-dev libboost-chrono-dev \
  libboost-program-options-dev libboost-thread-dev libdb++-dev python3 bsdextrautils
sh autogen.sh
export CXXFLAGS="-include cstdint -include limits -include stdexcept -include deque -include array -include string -O0 -g0 -Wno-deprecated-declarations -DBOOST_BIND_GLOBAL_PLACEHOLDERS"
./configure --without-gui --disable-tests --disable-bench --disable-zmq --without-miniupnpc \
  --with-incompatible-bdb --disable-shared
make -C src -j3 CXXFLAGS="$CXXFLAGS -include boost/bind.hpp" mazad maza-cli
mkdir -p runtime
# Preserve Debian's specific versions of Boost, Berkeley DB and libevent.
ldd src/mazad src/maza-cli | awk '/lib(boost|db|event)/ && $2 == "=>" {print $3}' | sort -u |
  while read -r lib; do cp -L "$lib" runtime/; done
