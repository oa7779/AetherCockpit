# Anleitung für Betatester

AETHER 0.9.0-beta.1 ist eine öffentliche Vorabversion, kein Release Candidate
und keine Produktionsfreigabe. Diese Anleitung beschreibt einen
risikoarmen
Bedienungsrundgang, keine Aufforderung zu produktiven Änderungen.

## Vor dem Start

- Nur ein vollständiges Setup- oder Portable-Paket aus einer vertrauenswürdigen Quelle
  verwenden und die veröffentlichte SHA-256-Prüfsumme vergleichen.
- Das vollständige Paket entpacken; keine einzelne EXE aus dem Ordner lösen.
- Keine Warnungen zu unsignierter oder nicht vertrauenswürdiger Software
  umgehen.
- Vor Änderungen wichtige Daten sichern und nur die Funktion testen, deren
  Wirkung verstanden wurde.

Portable, Setup und Server sind getrennte Programmpakete. Modelldateien
sind in keinem davon enthalten. Die optionale lokale Modellinstallation ist
ein separater Zustimmungsablauf.

Ohne Modell bleibt AETHER manuell nutzbar. Intelligence zeigt **Lokale KI nicht
verfügbar** und bietet eine als solche gekennzeichnete regelbasierte Analyse.
Privilegierte install-only Funktionen benötigen weiterhin die Setup-Installation;
Portable installiert keinen Maintenance-Service.

## Optional: AST / ARIA lokal

Standalone ist Standard; ARIA wird nicht automatisch gesucht oder gekoppelt.
Setup akzeptiert `-AST` beziehungsweise `/AST` als reine Moduswahl.
Die spätere Koppelung erfolgt unter **Einstellungen > AST / ARIA** und auf der
bestehenden, persönlich authentifizierten ARIA-Seite `/aether-integration`.
Beide Vergleichscodes prüfen und auf beiden Seiten ausdrücklich bestätigen.
Nur dieselbe Windows-/WSL-Maschine und feste lesende Statusabfragen sind
unterstützt. Widerruf ist auf beiden Seiten möglich. Ein gespeicherter Schlüssel
oder eine gefundene Installation allein ist kein erfolgreicher Datenaustausch.
Details: [AST-/ARIA-Vertrag](docs/AST-ARIA-LOCAL-INTEGRATION.md).

## Code Signing und Installation

Die Windows-Binärdateien dieser Beta sind derzeit nicht code-signiert.
Prüfsummen für die veröffentlichten Artefakte sind in `SHA256SUMS.txt`
enthalten. SignPath-Code-Signing steht derzeit nicht zur Verfügung.
Die Prüfsumme ist keine öffentliche Code-Signatur.

Setup installiert den eigenen Maintenance-Service und prüft beim Update
den neuen Programmstand, bevor es das Upgrade festschreibt. Der Dienst
verwendet ein eigenes virtuelles Dienstkonto. Ein normales Portable-Entpacken
installiert keinen Dienst und ersetzt keinen Setup-/Upgrade-Test.
Angeforderte Windows-Berechtigungen nur für das bewusst gestartete,
prüfsummenverifizierte Setup bestätigen. Bei Fehlern nicht wiederholt
installieren oder Rollbackdaten löschen, sondern den Befund melden.

Zusätzliche Typed Actions und nicht ausdrücklich geprüfte Hardwarepfade
sind durch diese Beta nicht allgemein freigegeben.

## Bedienungsrundgang

1. AETHER starten und die Systemübersicht öffnen.
2. Hardware- und Sensoransichten prüfen. Fehlende Werte müssen als nicht
   verfügbar erkennbar bleiben.
3. Zwischen Übersicht, Hardware, Diagnose und Hilfe navigieren.
4. AETHER Intelligence nur mit einer lesenden Systemfrage verwenden und
   Evidence sowie Validatorstatus prüfen.
5. Eine geführte Verwaltungsfunktion nur öffnen, um Vorschau und
   Bestätigung zu beurteilen. Keine Änderung bestätigen, wenn sie nicht
   ausdrücklich beabsichtigt ist.
6. Guardian als Entwicklungsbereich erkennen; daraus keine
   Produktionsfreigabe ableiten.

## Fehler melden

Für einen reproduzierbaren Bericht genügen:

```text
AETHER-Version:
Windows-Version:
Schritte zum Nachstellen:
Erwartetes Ergebnis:
Tatsächliches Ergebnis:
Fehlermeldung:
```

Screenshots und Diagnosen vor Weitergabe auf Kontonamen, Gerätekennungen,
private Pfade, Prozesse und Netzwerkinformationen prüfen. Keine vollständigen
Systemberichte oder Rohdaten ungeprüft öffentlich teilen.

Weitere Hinweise:
[Installation](docs/INSTALLATION.md),
[Benutzerhandbuch](docs/USER-GUIDE.md) und
[Sicherheit und Datenschutz](docs/SECURITY-AND-PRIVACY.md).
