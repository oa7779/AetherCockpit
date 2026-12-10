# AETHER

![AETHER-Logo](docs/images/aether-logo.png)

**Eine Windows-Kommandozentrale für den eigenen Rechner.**

Meine Ausgangsfrage war ziemlich einfach:

Warum brauche ich unter Windows so viele unterschiedliche Programme und
Verwaltungsoberflächen, um zu verstehen, was auf meinem eigenen Rechner
passiert?

Task-Manager, Geräte-Manager, Ereignisanzeige, Dienste, Aufgabenplanung,
Systeminformationen, PowerShell, Herstellerprogramme und verschiedene
Hardwarewerkzeuge zeigen jeweils nur einen Teil des Ganzen.

AETHER ist mein Versuch, daraus ein zusammenhängendes Cockpit zu machen.
Nicht jedes vorhandene Windows-Werkzeug ersetzen, sondern einen
gemeinsamen Ausgangspunkt schaffen.

![AETHER-Systemübersicht im Windows-Modern-Modus](docs/images/01-cockpit-modern-dark.png)

*AETHER Cockpit mit Navigation, Hardwarezustand und Verwaltungsbereichen.
Die Aufnahme stammt aus dem Beta-54-Prüfstand.*

## Wie AETHER entstanden ist

AETHER begann als Idee für ein Hardware- und Windows-Systemcockpit. Ich
wollte aktuelle Hardware sehen, Temperaturen und Last verstehen, Prozesse
einordnen, Windows-Zustände erkennen und Diagnose nicht über zehn
Programme verteilen.

Aus der Idee wurde mit der Zeit deutlich mehr. Nicht, weil von Anfang an
ein großer Masterplan existierte, sondern weil sich bei jeder neuen
Funktion dieselbe Frage stellte:

**Warum liegt diese Information eigentlich wieder in einem anderen
Windows-Werkzeug?**

AETHER ist an dieser Frage gewachsen.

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

![Retro-Neon Mainboard, Tag](docs/images/09-mainboard-day.png)

*AETHER-Mainboard mit synthetischen Testdaten zur Darstellung der
Hardwareoberfläche.*

## Was AETHER heute ist

AETHER ist inzwischen deutlich mehr als ein Hardwaremonitor. Die
vorhandenen Bereiche bringen Informationen aus Windows und der Hardware
in einer gemeinsamen Oberfläche zusammen.

### System und Hardware

- Systemübersicht mit verfügbaren CPU-, RAM-, GPU-, Datenträger- und
  Netzwerkwerten
- Mainboard- und Hardwareansichten
- CPU, GPU, Speicher, Datenträger und vorhandene Sensoren
- Prozesse und ausgewählte Leistungszusammenhänge
- SMART- und NVMe-Befunde, soweit vom System verfügbar

Nicht jede Hardware liefert dieselben Daten. Fehlende Sensoren bleiben
nicht verfügbar; Herstellergrenzen und Temperaturgrenzen sind keine
Messwerte.

### Windows-Diagnose und Verwaltung

- Ereignisse, Geräte, Treiber, Dienste und Aufgaben
- Autostart und ausgewählte Netzwerkzustände
- Systemzustand und technische Hinweise
- geführte Abläufe für vorhandene Verwaltungsaufgaben
- historische Zustände und ausgewählte Baselines
- Guardian als Entwicklungsbereich zur Beurteilung von Änderungen und
  Systemabweichungen

Analyse und Änderung bleiben getrennt. AETHER ändert Windows nicht ungefragt.
Vor unterstützten Änderungen zeigt es Ziel und erwartete Wirkung.

![Guardian](docs/images/06-guardian.png)

*Guardian mit synthetischen Testdaten zur Demonstration der Oberfläche.
Guardian befindet sich weiterhin in Entwicklung.*

![AETHER zentrale Systemverwaltung](docs/images/17-client-admin.png)

*Zentrale Systemverwaltung und geführte Berechtigungsansicht. Aufnahme
aus dem reproduzierbaren UI-Test.*

![AETHER Diagnoseeinstellungen](docs/images/18-client-diagnostics.png)

*Warn-, Sensor- und Diagnoseeinstellungen. Aufnahme aus dem
reproduzierbaren UI-Test.*

![AETHER Netzwerkansicht](docs/images/19-network.png)

*Netzwerk- und Mitschnittansicht mit synthetischen Daten und sichtbaren
Bestätigungsschranken.*

## Zwei Darstellungsarten

Retro-Neon bleibt die sichtbare AETHER-Signatur. Daneben gibt es eine
zurückhaltendere Windows-Modern-Darstellung.

![AETHER Cockpit, Windows Modern hell](docs/images/02-cockpit-modern-light.png)

*Windows Modern hell mit denselben Aufgabenbereichen und verständlicher
Statusdarstellung.*

![Retro-Neon Mainboard, Nacht](docs/images/10-mainboard-night.png)

*AETHER-Mainboard in der Retro-Neon-Nachtdarstellung. Die Werte sind
synthetische Testdaten.*

## Lokale Assistenz

AETHER besitzt auch eine lokale Assistenzfunktion.

Windows und die Hardware liefern die eigentlichen Daten. Phi 4 Mini hilft
dabei, diese Daten verständlich zusammenzufassen und technische
Zusammenhänge zu erklären. AETHER prüft die Aussagen anschließend wieder
anhand der vorhandenen Systemdaten.

**AETHER misst. Das Modell hilft beim Einordnen.**

![AETHER Intelligence](docs/images/04-aether-intelligence.png)

*AETHER Intelligence mit lokalem Modellstatus, technischem Kontext und
Systeminformationen.*

![Technische Prüfung von AETHER Intelligence](docs/images/07-intelligence-evidence.png)

*Technische Belege, geprüfte Aussagen und Validierungsbereich von AETHER
Intelligence.*

### Phi und Nemotron

Phi 4 Mini ist für Beta 55 der geprüfte lokale Modellpfad. Nemotron wurde
untersucht, aber nicht für den automatischen Beta-55-Pfad freigegeben.

## AETHER Local AI Setup

AETHER bringt einen eigenen Einrichtungsassistenten für die lokale
Assistenz mit. Er prüft:

- Hardware
- vorhandene Ollama-Umgebung
- AETHER-Modellspeicher
- Phi 4 Mini
- erforderliche Dateien

Eine vorhandene Benutzer-Ollama-Installation bleibt unangetastet. AETHER
verwendet für seinen eigenen Modellbetrieb einen getrennten Zustand.

![AETHER Local AI Setup](docs/images/05-local-ai-setup.png)

*AETHER Local AI Setup für den qualifizierten Phi-4-Mini-Pfad.*

Die Programmpakete enthalten keine Modelldateien. Die normale AETHER-Nutzung
lädt weder Ollama noch Phi 4 Mini im Hintergrund herunter.

## Optionaler AETHER Server

AETHER Server ist die optionale Erweiterung für mehrere Rechner. Der
einzelne Client funktioniert vollständig ohne Server.

Der Server ist für eine Geräteübersicht, zentrale Zustände und vorhandene
Verwaltungsfunktionen gedacht. In Beta 55 führt er keine serverseitige
Modellinferenz aus.

![AETHER Server – Flottenübersicht](docs/images/11-server-fleet.png)

*AETHER Server mit synthetischen Testgeräten zur Demonstration der
zentralen Verwaltung.*

![AETHER Server – Gerätedetails](docs/images/12-server-device.png)

*AETHER Server mit synthetischen Testgeräten zur Darstellung von
Gerätedetails und zugehörigen Zuständen.*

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

Neue lokale Modelle kommen nur dann hinzu, wenn sie zuverlässig genug für
einen klaren Produktpfad sind. Funktionen, die nur Ziel sind, werden nicht
als bereits fertig dargestellt.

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

## AETHER 0.9.0 Beta 1

`0.9.0-beta.1` ist das aktuelle öffentliche Beta-Releaseziel, kein Release
Candidate und keine Produktionsfreigabe. Der Stand ergänzt den vorhandenen
Cockpit-Umfang um den eigenen Maintenance-Service, manifestgebundene
Programmdateien sowie Startup-Healthcheck und Rollback beim Produktupdate.
Die lokale Dienstidentität akzeptiert denselben reinen EXE-Pfad mit oder
ohne äußere Anführungszeichen; Fremdpfade und zusätzliche Argumente bleiben
abgelehnt.

Die Windows-Binärdateien dieser Beta sind derzeit nicht code-signiert.
Prüfsummen für die veröffentlichten Artefakte sind in `SHA256SUMS.txt`
enthalten. Hardware- und Sensorabdeckung hängen vom jeweiligen Gerät,
Treiber und Windows-System ab. Die Beta enthält keine neue pauschale
Modell- oder Typed-Action-Freigabe.

Intelligence nutzt vorhandene freigegebene lokale Provider und kennzeichnet
regelbasierte Antworten ohne Sprachmodell. Modellgewichte sind nicht enthalten;
manuelle Funktionen bleiben ohne KI verfügbar. Guardian liefert Zustände,
Diagnosen und Fälle; noch nicht qualifizierte Trace-Funktionen bleiben gesperrt.

Standalone bleibt Standard. Optional ermöglicht Setup mit `-AST` (auch `/AST`)
die lokale AST-/ARIA-Koppelung. Unter **Einstellungen > AST / ARIA** kann auch
eine bestehende Installation bewusst gekoppelt werden. Erforderlich sind die
Bestätigung des Windows-Benutzers und ein persönlich angemeldeter, berechtigter
ARIA-Administrator. Nur fünf feste Statusabfragen sind freigegeben, keine
Fernadministration. [Vertrag und Grenzen](docs/AST-ARIA-LOCAL-INTEGRATION.md).

Einzelheiten stehen in den [Release Notes](docs/RELEASE-NOTES-0.9.0-beta.1.md).

## Download

### Setup

[AETHER-0.9.0-beta.1-Setup-win-x64.exe](https://github.com/oa7779/AetherCockpit/releases/download/v0.9.0-beta.1/AETHER-0.9.0-beta.1-Setup-win-x64.exe)

### Portable

[AETHER-0.9.0-beta.1-Portable-win-x64.zip](https://github.com/oa7779/AetherCockpit/releases/download/v0.9.0-beta.1/AETHER-0.9.0-beta.1-Portable-win-x64.zip)

Das Archiv vollständig in einen eigenen Ordner entpacken. DLLs, Runtime
und Begleitdateien bleiben zusammen.

### Server

[AETHER-0.9.0-beta.1-Server-win-x64.zip](https://github.com/oa7779/AetherCockpit/releases/download/v0.9.0-beta.1/AETHER-0.9.0-beta.1-Server-win-x64.zip)

Der Server ist für den Betrieb eines einzelnen PCs nicht erforderlich.

- [0.9-Beta-Release nach Veröffentlichung](https://github.com/oa7779/AetherCockpit/releases/tag/v0.9.0-beta.1)
- [SHA256SUMS.txt](https://github.com/oa7779/AetherCockpit/releases/download/v0.9.0-beta.1/SHA256SUMS.txt)

Vor dem Start Herkunft und SHA-256-Prüfsumme kontrollieren. Schutzfunktionen
wegen einer Warnung nicht deaktivieren.

## Weitere Dokumentation

- [Funktionsübersicht](docs/FEATURES.md)
- [Installation](docs/INSTALLATION.md)
- [Benutzerhandbuch](docs/USER-GUIDE.md)
- [Hardware und Sensoren](docs/HARDWARE-SENSORS.md)
- [AETHER Intelligence](docs/INTELLIGENCE-ARCHITECTURE.md)
- [Lokale Modellinstallation](docs/INTELLIGENCE-MODEL-INSTALLATION.md)
- [Systemverwaltung](docs/USER-GUIDE.md#verwaltung)
- [Netzwerk und Mitschnitt](docs/NETWORK.md)
- [Zentrale Verwaltung](docs/CENTRAL-MANAGEMENT.md)
- [Sicherheit und Datenschutz](docs/SECURITY-AND-PRIVACY.md)
- [Versionsgeschichte](CHANGELOG.md)

## Lizenz

Lizenz- und Drittanbieterhinweise stehen in [LICENSE](LICENSE) und
[THIRD-PARTY-NOTICES](THIRD-PARTY-NOTICES.md).
