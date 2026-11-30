#!/bin/sh
# Build wrapper for tests on the shared 4-core box: respect the common build lock.
DOTNET="${DOTNET_ROOT:-$HOME/.dotnet}/dotnet"
exec flock "$HOME/tmp/lean-build.lock" nice -n 19 ionice -c3 "$DOTNET" "$@"
