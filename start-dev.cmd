@echo off
rem IT-Desk im Entwicklungsmodus bauen und starten.
rem   start-dev.cmd              normal starten
rem   start-dev.cmd demo         mit Demo-Datei (wird bei Bedarf erzeugt)
rem   start-dev.cmd pfad.itdesk  bestimmte Datei öffnen
setlocal
cd /d "%~dp0"

set "ARG=%~1"
if /i "%ARG%"=="demo" (
    if not exist "artifacts\demo.itdesk" (
        echo Demo-Datei wird erzeugt ...
        dotnet run --project tools\DemoData || goto :fehler
    )
    set "ARG=%~dp0artifacts\demo.itdesk"
    rem Nur Debug-Builds: Demo-Datei ohne Passwortabfrage entsperren (Testwert aus tools\DemoData)
    set "ITDESK_DEV_PASSWORD=Demo-Passwort-2026"
)

echo IT-Desk wird gebaut ...
dotnet build src\ITDesk.App -c Debug -v q -nologo || goto :fehler

start "" "src\ITDesk.App\bin\Debug\net10.0\ITDesk.exe" %ARG%
exit /b 0

:fehler
echo.
echo Build fehlgeschlagen.
pause
exit /b 1
