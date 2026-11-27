#!/bin/sh
set -eu

# Railway mounts volumes as root. Allow the app user to write its dedicated state folder.
if [ "$(id -u)" = "0" ]; then
    if [ "${RAILWAY_VOLUME_MOUNT_PATH:-}" = "/app/data" ]; then
        chown app:app /app/data
    fi
    exec setpriv --reuid=app --regid=app --init-groups -- dotnet /app/Saadi.dll "$@"
fi

exec dotnet /app/Saadi.dll "$@"
