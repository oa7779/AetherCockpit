# AETHER 0.9.0 Beta 1

Tag: `v0.9.0-beta.1`. GitHub-Prerelease, kein Release Candidate und keine
Produktionsfreigabe. Veröffentlichung erst nach den Beta-Release-Gates.

## Änderungen

- Eigener Maintenance-Service mit virtuellem Dienstkonto, authentifiziertem
  lokalem IPC und eigenem Runtime-Worker.
- Programmdateimanifest mit Hash-/Längenprüfung, Startup-Healthcheck vor dem
  Upgrade-Commit und kontrolliertem Rollback bei Updatefehlern.
- Semantisch gleicher reiner Service-EXE-Pfad mit oder ohne äußere Quotes;
  zusätzliche Argumente und fremde EXE-Pfade bleiben abgelehnt.
- Korrigierte Runtime-Pfadverarbeitung und Manifest-Enumeration unter
  Windows PowerShell 5.1 sowie UTF-8-Programmmanifeste ohne BOM.
- Unveränderter vorhandener Cockpit-, Hardware- und Diagnoseumfang.
- Intelligence mit vorhandenen lokalen Providern und sichtbar gekennzeichneter
  regelbasierter Analyse ohne Modell. Guardian bleibt auch manuell erreichbar.
- Optionale lokale Windows-/WSL-AST-/ARIA-Integration mit ausdrücklicher
  beidseitiger Zustimmung, bestehender ARIA-Administratoranmeldung, geschützten
  Pairing-Schlüsseln, Replay-Schutz, Audit und Widerruf. Nur fünf feste lesende
  Statusabfragen; keine Shell und keine Maintenance-Aktionen.

## Pakete und Voraussetzungen

- Windows x64; die Build- und Laufzeitgrundlage ist .NET 10.
- `AETHER-0.9.0-beta.1-Setup-win-x64.exe`
- `AETHER-0.9.0-beta.1-Portable-win-x64.zip`
- `AETHER-0.9.0-beta.1-Server-win-x64.zip` als optionales separates Serverpaket.
- `BETA-RELEASE-MANIFEST.json` mit Versions-, Build- und Quellfingerprint.
- `SHA256SUMS.txt` für die veröffentlichten Paket- und Manifestdateien.

Portable vollständig entpacken; der Maintenance-Service wird über Setup
installiert. Modellgewichte sind nicht enthalten. Lokale Modellinstallation
bleibt ein separater Zustimmungsablauf. Hardware-/Sensorabdeckung hängt vom
Gerät und dessen Treibern ab.

Standalone ist Standard. Setup `-AST` (auch `/AST`) setzt nur den Modus;
Koppelung erfolgt separat unter **Einstellungen > AST / ARIA**. Eine vorhandene
Installation kann später optieren. Der [AST-Vertrag](AST-ARIA-LOCAL-INTEGRATION.md)
beschreibt die lokale Grenze. Der isolierte Windows-/WSL-Test ist kein Nachweis
einer echten Betreiberkoppelung.

## Code Signing

Die Windows-Binärdateien dieser Beta sind derzeit nicht code-signiert.
Prüfsummen für die veröffentlichten Artefakte sind in `SHA256SUMS.txt`
enthalten. SignPath-Code-Signing ist derzeit nicht verfügbar.
Prüfsummen ersetzen keine öffentliche Code-Signatur.

## Beta-Grenzen

Guardian bleibt ein Entwicklungsbereich. Nicht real qualifizierte Typed
Actions und zusätzliche Negativ-IPC-Pfade sind keine allgemeine Freigabe.
Diese Veröffentlichung begründet keine neue Modellqualifikation.

Siehe [Beta-Testanleitung](../BETA-TESTANLEITUNG.md) und
[Sicherheit und Datenschutz](SECURITY-AND-PRIVACY.md).
