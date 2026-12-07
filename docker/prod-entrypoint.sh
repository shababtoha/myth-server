#!/bin/sh
# Render sets PORT. The image default is 8080 when PORT is unset.
if [ -n "${PORT:-}" ]; then
  export ASPNETCORE_URLS="http://+:${PORT}"
fi
exec dotnet Godwoven.Server.dll "$@"
