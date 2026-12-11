# AETHER

![AETHER-Logo](docs/images/aether-logo.png)

**AETHER ist eine KI-gestützte Windows-Plattform zur Systemkontrolle, Diagnose,
Wartung, Reparatur und zum Schutz einzelner und zentral verwalteter Systeme.**

Windows verteilt relevante Informationen heute über Ereignisanzeige,
Geräteverwaltung, Dienste, Aufgabenplanung, Hardwarewerkzeuge, Sensorprogramme,
Netzwerkdiagnose und administrative Konsolen. AETHER führt die vorhandenen
Beobachtungen in einer gemeinsamen Oberfläche zusammen und macht technische
Zusammenhänge, Abweichungen und mögliche Maßnahmen nachvollziehbar.

Die heutige Positionierung ist ausdrücklich ein Windows-Werkzeug: Modelle,
lokale Laufzeiten und Provider sind technische Bestandteile. AETHER selbst
bleibt die Produktplattform für Kontrolle und Administration.

## Wie AETHER entstanden ist

Meine Ausgangsfrage war ziemlich einfach:

Warum brauche ich unter Windows so viele unterschiedliche Programme und
Verwaltungsoberflächen, um zu verstehen, was auf meinem eigenen Rechner
passiert?

Task-Manager, Geräte-Manager, Ereignisanzeige, Dienste, Aufgabenplanung,
Systeminformationen, PowerShell, Herstellerprogramme und verschiedene
Hardwarewerkzeuge zeigen jeweils nur einen Teil des Ganzen.

AETHER begann als Idee für ein Hardware- und Windows-Systemcockpit. Ich
wollte aktuelle Hardware sehen, Temperaturen und Last verstehen, Prozesse
einordnen, Windows-Zustände erkennen und Diagnose nicht über zehn
Programme verteilen.

Aus der Idee wurde mit der Zeit deutlich mehr. Nicht, weil von Anfang an
ein großer Masterplan existierte, sondern weil sich bei jeder neuen
Funktion dieselbe Frage stellte:

**Warum liegt diese Information eigentlich wieder in einem anderen
Windows-Werkzeug?**

AETHER ist an dieser Frage gewachsen: vom gemeinsamen Ausgangspunkt für
den eigenen Rechner hin zu einer Plattform mit lokaler Intelligence,
Guardian, kontrollierter Wartung und optionaler Mehrrechnerverwaltung.

## Warum AETHER so aussieht

Meine Vorstellung davon, wie ein Computer aussehen und funktionieren
sollte, ist nicht in den letzten Jahren entstanden. Sie kommt aus den 80ern
und 90ern.

Ich bin mit dieser PC-Welt groß geworden. 386er, DOS, Windows 3.x,
Windows 95, Bootdisketten, Steckkarten, Jumper, Treiber, Kabel, Aufrüsten,
Fehler suchen und Systeme neu aufsetzen gehörten dazu. Wenn etwas nicht
funktionierte, konnte man selten einfach auf einen Knopf drücken. Man
musste verstehen, was der Rechner macht.

Genau das hat mich geprägt. Ich will bis heute nicht nur wissen, dass
etwas funktioniert. Ich will verstehen, warum.

Gleichzeitig zeigten Filme, Spiele und Computerzeitschriften damals eine
bestimmte Vorstellung vom Computer der Zukunft: dunkle Kommandozentralen,
leuchtende Anzeigen, technische Instrumente, Raster, Statusanzeigen und
Systeme, die ihren eigenen Zustand sichtbar machen.

Das Retro-Neon-Design, das Mainboard und die Instrumente sind deshalb
keine nachträglich aufgesetzte Dekoration. Sie verbinden die Computerwelt,
mit der für mich alles angefangen hat, mit der Zukunft, die ich mir damals
vorgestellt habe.

**Im Grunde baue ich mit AETHER ein Stück der PC-Zukunft, die ich mir in
den 90ern gewünscht hätte.**

## Ziel

AETHER soll helfen, Zustände und Änderungen einzuordnen:

- Was passiert?
- Seit wann passiert es?
- Welche Komponenten sind betroffen?
- Welche Ereignisse hängen möglicherweise zusammen?
- Was ist durch technische Daten belegt?
- Welche Abweichungen bestehen?
- Welche Handlungsmöglichkeiten gibt es?
- Welche Maßnahme ist zulässig?
- Was wurde geändert?
- Welche Wiederherstellungsoption besteht?

Der Nutzer erhält Beobachtungen und Vorschläge. Kritische oder privilegierte
Änderungen werden nicht ungefragt ausgeführt.

Langfristig soll AETHER einen erheblichen Teil klassischer Aufgaben eines
externen IT-Dienstleisters in mittelständischen Unternehmen technisch
übernehmen beziehungsweise automatisieren können: kontinuierliche
Überwachung, Ursachenanalyse, Diagnose, kontrollierte Wartung, Reparatur,
Nachvollziehbarkeit und zentrale Verwaltung. Das ist das langfristige
Zielbild, nicht die Behauptung, dass AETHER 0.9 einen externen
IT-Dienstleister bereits vollständig ersetzen kann.

## Was heute verfügbar ist

Die folgenden Abbildungen sind ältere Testaufnahmen und keine neu erzeugten
0.9-Screenshots. Dargestellte Testwerte und Testgeräte sind synthetisch.

### Systemübersicht und Hardware

- CPU-, Arbeitsspeicher-, GPU-, Datenträger-, Netzwerk- und Prozessübersicht
- Hardwaretopologie, Sensorwerte und SMART-/NVMe-Einordnungen soweit verfügbar
- Anzeige von Zustandsänderungen, Ereignissen und technischen Befunden
- getrennte Ansichten für Übersicht, Hardware, Ereignisse, Dienste und Diagnose

Nicht jedes Gerät stellt alle Messwerte bereit. Fehlende Herstellerdaten oder
Sensoren werden nicht als Messwerte erfunden.

![AETHER-Systemübersicht im Testzustand](docs/images/01-cockpit-modern-dark.png)

*Ältere Testansicht des Cockpits während der Initialisierung; Messwerte stehen
in dieser Aufnahme noch nicht zur Verfügung.*

![AETHER-Hardwareansicht mit synthetischem Mainboard](docs/images/09-mainboard-day.png)

*Ältere Hardwareansicht mit synthetischen Testgeräten und ohne Live-Messwerte.*

### Windows-Diagnose und Verwaltung

- Geräte-, Treiber-, Dienst-, Netzwerk- und Ereignisanalyse
- Autostart-, Aufgaben-, Speicher- und ausgewählte Systemzustandsprüfungen
- geführte Verwaltungsaktionen mit definierten Freigabe- und Berechtigungsgrenzen
- technische Belege und Nachprüfungen vor und nach unterstützten Maßnahmen

Analyse und Änderung sind getrennt. Unzulässige, unbekannte oder unvollständig
belegte Maßnahmen werden blockiert oder für eine lokale Entscheidung angeboten.

![AETHER-Netzwerkansicht mit synthetischen Testdaten](docs/images/19-network.png)

*Ältere Testansicht der Netzwerkdiagnose mit synthetischen Paketdaten und
Dokumentationsadressen.*

### AETHER Intelligence

AETHER Intelligence verbindet Systemdaten mit lokalen Analysepfaden. Die
Intelligence erhält technische Beobachtungen, Hardware- und Windows-Zustände
sowie den für die Analyse verfügbaren Kontext. Aussagen werden gegen Daten und
einen festen Capability-Vertrag geprüft.

- technische Zusammenfassungen und Zustandsbewertungen
- regelbasierte Antworten ohne geeignetes lokales Sprachmodell
- lokale Provideranbindung statt einer zentralen Pflicht-Cloud
- begrenzte Capability-Gates für Modell- und Aktionsfreigaben
- lokale Benutzerfreigabe für sicherheitsrelevante Maßnahmen

Ein Sprachmodell wird nicht als Beweis für technische Fakten behandelt. Ohne
geeigneten lokalen Provider bleiben manuelle Cockpitfunktionen verfügbar;
KI-Funktionen können eingeschränkt sein.

### AETHER Guardian

Guardian beobachtet ausgewählte AETHER- und Systemzustände, bildet Fälle und
pflegt einen kontrollierten Recovery-/Action-Vertrag. Dabei gelten festgelegte
Risikostufen und Freigabebedingungen:

- Beobachtung und Diagnose
- Anzeige vorgeschlagener Maßnahmen
- reversible AETHER-eigene Recovery-Aktionen
- Benutzerfreigabe für Systemänderungen
- Elevation für privilegierte Maßnahmen
- Audit und Nachprüfung

Guardian ist kein autonomer Zugriff auf beliebige Windows-Funktionen.
Aktionskatalog, Berechtigung, Zustand und Wirkung werden getrennt geprüft.

![AETHER Guardian im ungeprüften Ausgangszustand](docs/images/06-guardian.png)

*Ältere Guardian-Testansicht im ungeprüften Ausgangszustand.*

### Wartung, Reparatur und Lifecycle

- eigener Maintenance-Service und eigener Maintenance-Host
- authentifizierter lokaler IPC-Verkehr
- Programmdateimanifest mit Hash- und Längenprüfung
- Startup Health vor einem Upgrade-Commit
- kontrollierter Rollback bei Upgradefehlern
- kontrollierte Service-, Host- und Lifecycle-Vorgänge
- Auditfähige Systemmaßnahmen und separate Verifikation

Die Wartungsfunktionen sind an den vorhandenen Identitäts-, Manifest- und
Freigabevertrag gebunden. Sie sind keine generelle Möglichkeit, beliebige
Systemänderungen ohne Berechtigung auszuführen.

## Einzelplatz

Der installierte Einzelplatz stellt die vollständige lokale Oberfläche,
Diensteinbindung und privilegierte Wartungsverträge bereit. Die Portable-Ausgabe
läuft ohne Installation, besitzt aber keinen vollständigen Dienstumfang:

- Cockpit und manuelle Diagnosefunktionen bleiben verfügbar
- lokale KI-Funktionen können providerabhängig eingeschränkt sein
- keine Modellgewichte im Programmarchiv
- Maintenance- und privilegierte Integrationsebenen entsprechen nicht einer
  vollständig installierten Ausgabe

Portable wird in einen eigenen Ordner entpackt. Setup-Dateien, DLLs und
Begleitdateien müssen zusammenbleiben.

Standalone ist der Standard. Eine separate AST-/ARIA-Integration ist optional,
geschützt und auf ausdrücklich freigegebene read-only Statusabfragen begrenzt.
Sie ist keine Shell- oder Fernadministrationsschnittstelle.

## Vom Einzelplatz zum AETHER Server

AETHER Server ist die optionale zentrale Erweiterung für mehrere verwaltete
Cockpits. Der Einzelplatz kann ohne Server betrieben werden.

Aktuell unterstützt der Server nachweisbare Verwaltungsabläufe für:

- einmalige Geräte-Einschreibung
- manuelle Gerätefreigabe und Sperrung
- Device-Tokens für freigegebene Cockpits
- zentrale Geräte- und Zustandsübersicht
- Aufnahme diagnostischer Reports
- Aufnahme deduplizierter Health Cases
- Seitenliste und Detailabruf von Reports
- administratorgeschützte Verwaltungsendpunkte
- begrenzte Aufbewahrungs- und Bereinigungsabläufe

Der Server ist kein permanenter Clouddienst im Produkt. Die Kommunikation
nutzt den vorhandenen lokalen beziehungsweise selbst betriebenen Managervertrag.
Zentrale Darstellung ersetzt nicht die lokale Berechtigung und Freigabe des
jeweiligen Cockpits.

![AETHER Server mit synthetischer Geräteflotte](docs/images/server-fleet-fixture-crop.png)

*Ausschnitt einer älteren Server-Testaufnahme mit synthetischen Geräten.*

![AETHER Server mit Details eines synthetischen Geräts](docs/images/server-device-fixture-crop.png)

*Ausschnitt einer älteren Server-Testaufnahme mit synthetischem Gerät und
synthetischem Diagnosebericht.*

## Wohin AETHER gehen soll

Langfristig möchte ich, dass AETHER immer weniger einzelne Informationen
zeigt und immer besser verständlich macht, wie diese Informationen
zusammenhängen.

Ein Windows-Ereignis allein sagt oft wenig. Ein Prozess, eine Temperatur
oder ein Treiberzustand ebenfalls. Interessant wird es, wenn sichtbar wird:

- was gleichzeitig passiert ist
- was sich vorher verändert hat
- was vom normalen Zustand abweicht
- was wahrscheinlich zusammenhängt

Genau darin soll AETHER weiter wachsen. Ziele sind bessere zeitliche
Zusammenhänge, Hardware- und Softwarehistorie, Baselines, relevante
Abweichungen, nachvollziehbare Ursachenketten, kontrollierte
Reparaturabläufe und die bessere Verwaltung mehrerer Systeme.

Einige Bausteine dafür sind heute vorhanden; das weitergehende Zielbild
ist damit nicht vollständig erreicht. Neue lokale Modelle kommen nur dann
hinzu, wenn sie zuverlässig genug für einen klaren Produktpfad sind.
Funktionen, die nur Ziel sind, werden nicht als bereits fertig dargestellt.

AETHER soll den Rechner nicht ungefragt übernehmen. Es soll beobachten,
zusammenführen, erklären und Möglichkeiten anbieten. Ändern darf es erst
nach einer bewussten Entscheidung.

Wenn AETHER sein Ziel erreicht, soll bei einem Problem nicht mehr die erste
Frage sein: „Welches Windows-Werkzeug brauche ich dafür?“

Der erste Weg soll ins AETHER Cockpit führen, um beantworten zu können:

- Was passiert?
- Seit wann?
- Was hat sich verändert?
- Was hängt wahrscheinlich zusammen?
- Was ist tatsächlich belegt?
- Welche Möglichkeiten habe ich?

**Genau dafür baue ich AETHER.**

## Grenzen

AETHER repariert nicht jede Ursache automatisch. Es verhindert nicht sämtliche
Ausfälle und ersetzt keine menschliche Administration. Windows, Hardware,
Treiber, lokale Modelle und Berechtigungen können den verfügbaren Funktionsumfang
einschränken.

Die öffentliche 0.9-Beta ist keine Produktionsfreigabe und keine RC-Version.
Die Windows-Binärdateien sind nicht code-signiert. Prüfsummen ersetzen keine
öffentliche Signatur und müssen vor der Ausführung geprüft werden.

## Weitere Dokumentation

- [Funktionsübersicht](docs/FEATURES.md)
- [Installation](docs/INSTALLATION.md)
- [Benutzerhandbuch](docs/USER-GUIDE.md)
- [AETHER Intelligence](docs/INTELLIGENCE-ARCHITECTURE.md)
- [Lokale Modellinstallation](docs/INTELLIGENCE-MODEL-INSTALLATION.md)
- [Zentrale Verwaltung](docs/CENTRAL-MANAGEMENT.md)
- [AST-/ARIA-Integration](docs/AST-ARIA-LOCAL-INTEGRATION.md)
- [Sicherheit und Datenschutz](docs/SECURITY-AND-PRIVACY.md)
- [Versionsgeschichte](CHANGELOG.md)

## Lizenz

Lizenz- und Drittanbieterhinweise stehen in [LICENSE](LICENSE) und
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Download

Der öffentliche aktuelle Stand ist **AETHER 0.9.0 Beta 1**.

### Setup

[AETHER-0.9.0-beta.1-Setup-win-x64.exe](https://github.com/oa7779/AetherCockpit/releases/download/v0.9.0-beta.1/AETHER-0.9.0-beta.1-Setup-win-x64.exe)

### Portable

[AETHER-0.9.0-beta.1-Portable-win-x64.zip](https://github.com/oa7779/AetherCockpit/releases/download/v0.9.0-beta.1/AETHER-0.9.0-beta.1-Portable-win-x64.zip)

Das Archiv vollständig entpacken. Intelligence kann ohne geeigneten lokalen
Provider eingeschränkt sein. Manuelle Funktionen bleiben verfügbar.

### Server

[AETHER-0.9.0-beta.1-Server-win-x64.zip](https://github.com/oa7779/AetherCockpit/releases/download/v0.9.0-beta.1/AETHER-0.9.0-beta.1-Server-win-x64.zip)

Der Server ist für den Einzelplatzbetrieb nicht erforderlich.

- [AETHER 0.9.0 Beta 1 – Release](https://github.com/oa7779/AetherCockpit/releases/tag/v0.9.0-beta.1)
- [SHA256SUMS.txt](https://github.com/oa7779/AetherCockpit/releases/download/v0.9.0-beta.1/SHA256SUMS.txt)
- [BETA-RELEASE-MANIFEST.json](https://github.com/oa7779/AetherCockpit/releases/download/v0.9.0-beta.1/BETA-RELEASE-MANIFEST.json)

Vor dem Start Herkunft und SHA-256-Prüfsumme kontrollieren.
