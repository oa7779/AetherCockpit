# AETHER Designsystem

## Windows-Personalisierung

Die neue Windows-Designarchitektur verwendet **Windows 11 25H2 (Build 26200)**
als Mindestreferenz. Ältere Windows-Versionen bleiben außerhalb dieses
Personalisierungsvertrags. Spätere Versionen werden nicht pauschal als
kompatibel behauptet, sondern über eine zentrale Capability-Ermittlung
freigegeben.

Die drei Verträge sind technisch getrennt:

| Vertrag | Wirkung |
|---|---|
| AETHER Wallpaper | normale, eigenständige 4K-PNG-Datei über die Windows-Wallpaper-Schnittstelle |
| AETHER Windows-Design | Wallpaper und nachweislich verfügbare Windows-Farbwerte; Rückweg vor Anwendung |
| AETHER-Bildschirmschoner | eigener AETHER-SCR-Vertrag, unabhängig vom Windows-Themeformat |

`.deskthemepack` ist für die Produktanwendung weder Auswahl- noch
Abhängigkeitsgrundlage. Der produktive Designmanager bietet keinen
Theme-Pack-Installationspfad an. Wallpaper kann unabhängig von späteren
Theme-Mechanismen angewendet werden. Es werden keine Systemdateien, Styles,
Explorer-Ressourcen oder Symbole gepatcht.

Vor einer Änderung werden die tatsächlich verfügbaren Fähigkeiten erkannt:

- Wallpaper anwenden
- Windows-Farbmodus ändern
- Rückweg lesen und wiederherstellen
- AETHER-Bildschirmschoner getrennt installiert

Jede Anwendung wird danach über die jeweilige Windows-Schnittstelle verifiziert.
Bei nicht verfügbarem oder abgelehntem Mechanismus wird kein Erfolg behauptet;
der Rückweg bleibt vorgemerkt. Für spätere Windows-Versionen wird derselbe
Capability-Vertrag erneut ausgewertet. Bis eine reale Windows-11-25H2-Abnahme
einschließlich Wallpaperwechsel und Rückweg vorliegt, gilt das Design-Recovery-
Gate als offen.

Die drei unabhängigen Kernmotive bleiben:

- AETHER SYSTEM SCAN
- AETHER COCKPIT
- AETHER MAINBOARD

## Identität

AETHER Retro-Neon bleibt die Hauptidentität: dunkle Flächen, Cyan als
Marken-/Aktivitätsfarbe, Magenta als Akzent, Grün nur für bestätigten Erfolg,
Amber für Aufmerksamkeit und Rot für echten Fehler. Mainboard-/Cockpit-
Instrumente bleiben. Neon ist ein Informationsmittel, keine Standarddekoration
jeder Karte.

## Tokens

Die gemeinsamen XAML-Tokens liegen in `Controls\NeonInputs.xaml`.

| Token | Wert | Verwendung |
|---|---:|---|
| `AetherSpace4` | 4 px | enges Symbol/Text-Paar |
| `AetherSpace8` | 8 px | Kontrollelement-/Zeilenabstand |
| `AetherSpace12` | 12 px | Kartenunterteilung, Formulare |
| `AetherSpace16` | 16 px | Standard-Seitenabstand |
| `AetherSpace20` | 20 px | Inhaltsgruppen |
| `AetherSpace24` | 24 px | Karten-/Dialoginnenraum |
| `AetherSpace32` | 32 px | Abschnittsabstand |

Schaltflächen verwenden 8–12 px vertikalen und 12–16 px horizontalen Innenraum.
Menüeinträge verwenden mindestens 8 px vertikalen Zielraum. Vorhandene
Sondermaße aus nativen WPF-/Monitorgrenzen bleiben zulässig; neue zufällige
Werte außerhalb der Skala benötigen einen dokumentierten Layoutgrund.

Radien: 4 px Eingabe, 8 px Hinweis/Karte, 12–16 px große Container. Kleine
asymmetrische Neon-Ecken bleiben in der Retro-Hauptidentität.

## Typografie

| Token | Wert | Verwendung |
|---|---:|---|
| `AetherTypeCaption` | 11 px | technische Beschriftung, xBar |
| `AetherTypeBody` | 13 px | normaler Fließ-/Listen­text |
| `AetherTypeSection` | 16 px | Abschnittstitel |
| `AetherTypeTitle` | 24 px | Seitenüberschrift |

Segoe UI ist der normale Produkttext. Consolas ist nur für Messwerte, IDs,
Pfade, Skript-/JSON-Ausgaben und Instrumentenbezeichnungen zulässig. Keine
dauerhafte Großschreibung langer Erklärtexte.

## Status

- Neutral: Grau/Blau.
- Information/aktiv: Cyan.
- Erfolgreich/gesund: Grün, nur nach bestätigter Wirkung.
- Hinweis/Warnung: Amber.
- Kritisch/Fehler: Rot.
- Zustimmung erforderlich: Amber plus expliziter Text.
- Nicht verfügbar/pausiert: gedämpft und Text, nicht Farbe allein.
- Magenta: Marke/Auswahl, niemals universelle Warnung.

## Rahmen, Fokus und Bewegung

Normale Karten verwenden matte Grenzfläche. Fokus nutzt Cyan oder Amber mit
deutlich sichtbarer Breite. Glow bleibt Navigation/Fokus/eindeutig aktiver
Komponente vorbehalten. Reduced Motion beendet dauerhafte Animation.

## xBar

Die Produktbezeichnung ist **xBar-Module**, nicht Gadgets. Vorhandene Module
sind CPU, GPU, Arbeitsspeicher, Temperaturen, Netzwerk und Datenträger.
Guardian und Leistungsmodus sind zwei zusätzliche Kurzmodule; sie beziehen
denselben Cockpit-Snapshot und starten keine zweite Sensor-, Netzwerk-,
Guardian- oder VM-Pipeline. Klein-/Mehrmonitor-/Vollbildzustand nutzt den
vorhandenen `SidebarWindow`-Vertrag.

Bis Modulreihenfolge und ein vollständiger Modulkonfigurator benutzerseitig
implementiert sind, gilt xBar als funktionsfähige Vorschau mit Einschränkungen,
nicht als abgeschlossene Premiumfunktion.
