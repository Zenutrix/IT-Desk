#!/usr/bin/env sh
# IT-Desk im Entwicklungsmodus bauen und starten (macOS/Linux).
#   ./start-dev.sh              normal starten
#   ./start-dev.sh demo         mit Demo-Datei (wird bei Bedarf erzeugt)
#   ./start-dev.sh pfad.itdesk  bestimmte Datei öffnen
set -e
cd "$(dirname "$0")"

arg="$1"
if [ "$arg" = "demo" ]; then
    [ -f artifacts/demo.itdesk ] || dotnet run --project tools/DemoData
    arg="$(pwd)/artifacts/demo.itdesk"
    # Nur Debug-Builds: Demo-Datei ohne Passwortabfrage entsperren (Testwert aus tools/DemoData)
    export ITDESK_DEV_PASSWORD="Demo-Passwort-2026"
fi

dotnet build src/ITDesk.App -c Debug -v q -nologo
exec dotnet src/ITDesk.App/bin/Debug/net10.0/ITDesk.dll ${arg:+"$arg"}
