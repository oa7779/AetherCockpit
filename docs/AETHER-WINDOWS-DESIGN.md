# AETHER Windows-Design

Der Designmanager ist optional und vom Guardian getrennt. Vorschau und Auswahl
ändern keine Windows-Einstellungen. Jede Anwendung verlangt eine ausdrückliche
Bestätigung und wird anschließend gegen den Windows-Zustand verifiziert.

## Freigegebene Wallpaper

Genau drei native PNG-Master mit 3840 × 2160 Pixeln sind im Produktkatalog:

1. **AETHER Synthwave Horizon**: klassisches Cyan-/Magenta-Raster, dunkle
   Wireframe-Berge und ruhiger linker Bereich für Desktop-Symbole.
2. **AETHER Neon Grid**: fast vollständig schwarz, präzises Raster, wenige
   Leiterbahnlinien und große Negativflächen.
3. **AETHER Outrun Mainboard**: Synthwave-Landschaft mit abstrakten
   Leiterbahnformen, die in das Raster übergehen; keine konkreten Komponenten
   oder erfundenen Messwerte.

Alle drei werden durch `build\New-AetherWallpapers.ps1` direkt in nativer 4K-
Auflösung gerendert. Das kanonische `src\SystemCockpit\Assets\aether-logo.png`
wird unverändert und mit erhaltenem Seitenverhältnis eingebettet. Ältere
Radar-, HUD-, Cockpit- und generische Motive gehören nicht zum aktiven Katalog.

## Nicht-blockierender Rückweg

Vor einer Änderung wird der tatsächlich gelesene Wallpaperpfad und optional
der Windows-Farbmodus atomar als persistenter Rückweg gespeichert. Der
Rückweg bleibt nach Schließen oder Neustarten von AETHER sowie nach einem
Windows-Neustart erhalten. Das Schließen eines Fensters löscht ihn nicht.

Nach erfolgreicher Anwendung bietet AETHER drei eindeutige Aktionen:

- **Änderungen behalten**: aktueller Zustand bleibt aktiv, Rückweg bleibt
  gespeichert, Dialog und Designmanager schließen.
- **Vorherigen Zustand wiederherstellen**: Wallpaper und Farbmodus werden
  wiederhergestellt und einzeln verifiziert; erst danach wird der Rückweg
  abgeschlossen.
- **Abbrechen**: keine weitere Änderung; der Entscheidungsdialog schließt, der Rückweg
  bleibt gespeichert.

Ein separater Button erlaubt ausschließlich nach ausdrücklicher Bestätigung,
den Rückweg zu verwerfen. Fehlgeschlagene Anwendungen oder Wiederherstellungen
überschreiben den gespeicherten Zustand nicht.

## Capability- und Fenstervertrag

Build 26200 ist nur das Mindest-Gate für Windows 11 25H2. Wallpaper lesen/
setzen, Farbmodus lesen/setzen, Bildschirmschoner und Rückweg werden separat
bewertet. Technische Details sind im Designmanager eingeklappt.

Die Darstellungseinstellungen blenden sich aus, während der Designmanager
geöffnet ist. Sichtbar sind so maximal das AETHER-Hauptfenster, der
Designmanager und ein kurzer Bestätigungsdialog.

## Ausgeschlossene Komponenten

Das Wallpaper enthält weder echte noch nachgebildete xBar, noch ein Cockpit,
Radar, HUD, Fake-Diagnosedaten oder fremde Logos. AETHER-xBar und Cockpit
werden separat über dem Wallpaper geprüft. Der Installer ändert Windows-
Personalisierung nicht und bietet aktuell nur die drei eingebetteten
Wallpaper zur späteren Einzelbestätigung an.

Sperrbildschirm, Mauszeiger, Systemicons, Bootloader, BCD, EFI, Sounds und
Cursor bleiben unverändert.
