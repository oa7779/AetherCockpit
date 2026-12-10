# Funktionsübersicht

AETHER verbindet lokale Windows- und Hardwareinformationen mit Diagnose,
Leistungsansichten und ausgewählten Verwaltungsabläufen. Die verfügbaren
Datenquellen unterscheiden sich je nach System; fehlende Werte bleiben als
nicht verfügbar gekennzeichnet.

## Systemübersicht

- Livewerte für CPU, Arbeitsspeicher, Datenträger und Netzwerk.
- Windows- und Gerätezustände mit sichtbarer Quellenabdeckung.
- Verlaufskurven und verfügbare Sensorwerte.

## Prozesse und Leistung

- Prozessübersicht mit Identitäts- und Leistungsdetails.
- Prozessbaum und begrenzte Historie für ausgewählte Messwerte.
- Belegte Beziehungen zu Windows-Diensten, Aufgaben, Verbindungen und
  Hardwarequellen, soweit die jeweiligen Provider die Zuordnung liefern.

Eine Prozess-I/O-Zahl ist kein Beweis physischer Datenträgeraktivität.
Ein Netzwerk-Endpunkt ist keine Netzwerkdatenrate.

## Hardware

- Hardwareinventar für Windows und verfügbare Gerätequellen.
- Sensoransichten mit Einheiten, Quelle und Verfügbarkeitsstatus.
- Datenträgerinformationen und verfügbare SMART-/NVMe-Befunde.
- Schematische Hardwareansichten, deren Zeichnung keine elektrische
  Topologie darstellt.

Temperaturgrenzen und andere Schwellenwerte sind keine Messwerte.

## Diagnose und Auswertung

- Windows- und Geräteprüfungen, Ereignisübersichten und lokale Berichte.
- Messwertvergleiche und ausgewählte lokale Aufzeichnungen.
- Hinweise auf fehlende oder eingeschränkte Quellen.

Eine Inventar- oder Ereignisanzeige bestätigt nicht die Funktionsfähigkeit
jeder Anwendung und ist für sich allein keine Ursachendiagnose.

## Wartung und Verwaltung

- Geführte Verwaltungsabläufe für ausgewählte Prozesse, Dienste, Aufgaben,
  Netzwerkeinstellungen und Windows-Funktionen.
- Vorschau des Ziels und der erwarteten Wirkung vor unterstützten Änderungen.
- Einzelbestätigung und anschließende Statusprüfung.
- Wartungspläne und Cache-Ansichten mit einer Vorschau der betroffenen
  Kategorien beziehungsweise Dateien.

Windows-Rechte, Richtlinien und externe Zustandsänderungen gelten weiterhin.
Nicht jede Aktion kann zurückgenommen werden. Die freie
Administratorkonsole führt eingegebene Befehle unmittelbar aus.

## AETHER Intelligence

AETHER Intelligence verbindet lokale Messungen mit Evidence und
kanonischen Claims. Der qualifizierte automatische Modellpfad verwendet
Phi 4 Mini (`phi4-mini:3.8b`) über den lokalen Ollama-Provider. Ein
strukturierter Antwortvalidator prüft Claims und ihre Belegreferenzen;
nicht belegbare oder widersprüchliche Aussagen werden abgelehnt.

Die lokale Modellinstallation erfolgt separat, mit ausdrücklicher
Lizenzannahme sowie Hardware- und Integritätsprüfung. Modelldateien sind
nicht Teil des Portable-Pakets. Eine gültige Referenzprüfung ist keine
allgemeine semantische Wahrheitsgarantie.

Der zentrale Modellmanager zeigt nur qualifizierte und zur automatischen
Auswahl freigegebene Katalogeinträge. Die Hardware-Tier-Anzeige beschreibt
gemessene Kapazität, erteilt aber keine Modellfreigabe. Die wiederverwendbare
AETHER-Presence visualisiert den Aktivitätszustand und bietet ein optionales
geometrisches Preset. Lokale deutsche Sprachausgabe ist standardmäßig
deaktiviert; nach ausdrücklichem Opt-in kann die sichtbare Produktantwort
per Klick mit einer installierten deutschen Windows-Stimme lokal vorgelesen
werden.

## Oberfläche und Desktop

- Eigenständige Retro-Neon-Cockpitoberfläche mit aufgabenbezogener Navigation.
- Live-Instrumente und Diagramme für verfügbare Messwerte.
- Desktopanzeigen und optionale Darstellungseinstellungen.
- Animationen lassen sich abschalten.

## AETHER Guardian

Guardian befindet sich in Entwicklung und ist keine freigegebene
Produktionsfunktion. Seine Entwicklungsansichten sind keine Zusage
qualifizierter Wiederherstellungs- oder Deep-Trace-Funktionen. Die
Langzeit-/Neustartbewertung und begrenzte Netzwerkproben laufen im lokalen,
begrenzt beobachtenden Wächterbetrieb. Die dokumentierten offenen Mess- und
Abnahmegrenzen sind weiterhin zu beachten. AETHER-Runtime- und
Serverwiederherstellung benötigen getrennte Freigaben; automatische Windows-
Neustarts oder Netzwerkreparaturen finden nicht statt.
Details und Grenzen stehen in [AETHER Guardian](GUARDIAN.md).

Update-, saubere Neuinstallation und Bereinigung sind in
[AETHER Update- und Bereinigungsvertrag](UPDATE-LIFECYCLE.md) festgelegt.
Die optischen Storage-Zugriffsgrenzen und der noch offene reale USB-CD-Test
stehen in [AETHER Datenträgerüberwachung](STORAGE-MONITORING.md).
Das Bildschirmschoner-Ressourcenbudget und die offenen Hardware-/GPU-Nachweise
stehen in [AETHER Bildschirmschoner – Ressourcenbudget](SCREENSAVER-PERFORMANCE.md).
Gaming-/Leistungsmodus und virtuelle Computer sind in
[PERFORMANCE-MODE.md](PERFORMANCE-MODE.md) und
[VIRTUAL-MACHINES.md](VIRTUAL-MACHINES.md) dokumentiert.
Der lokale 0.8-Release-Candidate enthält drei freigegebene native 4K-AETHER-
Logo-Wallpaper; die Installeroptionen und reale Designanwendung bleiben offen.
Vorhandene RC-Artefakte sind ausschließlich lokal und nicht veröffentlichungsfähig.

Optionale Windows-Designpakete sind vom Guardian getrennt. Derzeit gibt es
keine visuell freigegebenen AETHER-Wallpaper; nur unterstützte, ausdrücklich
ausgewählte Farbmoduskomponenten werden nach Bestätigung angewendet. Siehe
[AETHER Windows-Designpakete](AETHER-WINDOWS-DESIGN.md).

## Weiterführende Anleitungen

- [Benutzerhandbuch](USER-GUIDE.md)
- [Hardware und Sensoren](HARDWARE-SENSORS.md)
- [Verwaltung und Wartung](USER-GUIDE.md#verwaltung)
- [AETHER Intelligence](INTELLIGENCE-ARCHITECTURE.md)
- [Sicherheit und Datenschutz](SECURITY-AND-PRIVACY.md)
