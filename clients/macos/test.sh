#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/../.."
mkdir -p build
swiftc -O clients/macos/Protocol.swift clients/macos/ProtocolTests.swift -o build/protocol-tests
./build/protocol-tests "$@"
