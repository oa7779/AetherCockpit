# AETHER Guardian

Guardian beobachtet das System im Hintergrund, solange die Cockpit-Anwendung
läuft. Er benötigt weder eine dauerhaft offene Administratorshell noch einen
separaten Wächterprozess. Die Beobachtung ist standardmäßig aktiviert;
automatische Wiederherstellung der AETHER-Runtime und der AETHER-Serververbindung
sind getrennte Einstellungen und standardmäßig ausgeschaltet.

## Zentrale System-Health

`AetherSystemWatch` veröffentlicht einen unveränderlichen Health-Snapshot aus
den vorhandenen Live-, Windows-, Guardian-Netzwerk- und Managed-Action-Proben.
CPU/RAM/Sensoren werden aus lokalen Messwerten abgebildet; Windows Update,
PnP-Treiber und Defender-Erkennungen verwenden ausschließlich Read-only-
Aktionen. Updateangebote werden nicht installiert, Bedrohungen nicht automatisch
behandelt. Slow-Proben starten nach einer Minute und laufen anschließend in
ihrem jeweiligen Intervall, gestaffelt ab einer Minute nach dem Start;
Providerfehler markieren nur die betroffene Quelle und beenden den Watch nicht.

Health-History ist lokal auf 30 Tage und 1.024 Einträge begrenzt. Sie speichert
Zustandswechsel und Ereignisse, keine Update-EULA-Texte. Nicht vorhandene
Verträge wie ARIA/SharePoint sowie nicht verfügbare lokale Sensoren bleiben
`Unknown` beziehungsweise `NotConfigured`; fehlende Daten gelten nicht als
gesund. Windows-Updates werden aus der konfigurierten Windows-Update-/WSUS-
Quelle gesucht, ohne Download oder Installation.

Das Cockpit zeigt den zuletzt veröffentlichten Snapshot einschließlich
Überwachungs-, Sicherheits-, Neustart- und Konnektivitätsstatus. ARIA und
SharePoint bleiben ohne reale Clientverträge ausdrücklich nicht konfiguriert;
ein Offline-Transport ändert nicht den Zustand eines Unternehmensdienstes.
Die AETHER-Presence macht den Health-Status zusätzlich für Screenreader
verfügbar, ersetzt aber weder eine Benutzerfreigabe noch einen Repair-Handler.
Ein unabhängiger Komponentenmanifest-Verifier pinnt Candidate-Lock,
Runtime-Lock/-Manifest, Chat-Template, Semantic Contract und Settings-Schema.
Anwendungspfade sind relativ zum Installationsroot begrenzt; Reparsepunkte
werden abgelehnt. Kleine Artefakte werden vollständig gehasht und höchstens sieben Tage im
Prozessspeicher gecacht. Das 30B-GGUF wird im
regulären Watch-Zyklus nur anhand von Metadaten geprüft; vor der Nutzung
bleibt die bestehende Runtime-Prüfung mit Datei-Lease und Vollhash maßgeblich.

## Wächterbetrieb und Fälle

- Das reguläre Messintervall beträgt 30 Sekunden; begrenzte Netzwerk- und
  Langzeitproben laufen alle 15 Minuten. Der konfigurierte AETHER Manager wird
  alle fünf Minuten geprüft, aber nur nach erfolgreichen lokalen Gateway-,
  DNS- und Internetproben.
- Die Beobachtung pausiert vorsorglich bei erkanntem Vollbild/Präsentation,
  Installations-/Updateaktivität, hoher Systemlast, AETHER-Arbeit, Standby oder
  einem nicht zuverlässig messbaren Pausensignal. Windows-Standby-/Resume-
  Benachrichtigungen werden protokolliert. Fenstermodus-Spiele werden noch
  nicht zuverlässig erkannt.
- Behebbare Wächterfehler werden protokolliert und mit exponentiellem Backoff
  bis maximal fünf Minuten erneut versucht. Start/Ende und Pause/Resume-/Fehler-
  Übergänge werden gespeichert; erfolgreiche Einzelpolls erzeugen keine
  Ereignisflut.
- Fälle besitzen stabile IDs, korrelierte Befunde, begrenzte Beleg- und
  Maßnahmenhistorie, Schweregrad, Wiederholungen/Rückfälle, Ergebnis und
  ausstehende Entscheidung. Das lokale Journal begrenzt Fälle auf 512, bewahrt
  abgeschlossene Fälle 90 Tage auf, speichert höchstens 64 Wächterläufe und
  256 Wächterereignisse sowie maximal 2.880 Netzwerkproben aus den jüngsten
  30 Tagen.

## Grenzen der Selbstheilung

Der feste Maßnahmenkatalog beschreibt Voraussetzungen, Ausschlüsse, Rechte,
Freigabe, Zustimmung, Rückweg, Prüfung, Wiederholungsgrenze und Abkühlzeit.
Phi kann keine Maßnahme außerhalb dieses Katalogs erzeugen oder ausführen.

- **AETHER-Phi/Ollama-Runtime:** Eine Wiederherstellung wird nur für die
  katalogisierte AETHER-Runtime angeboten, nachdem Prozess-Lease,
  Prozessidentität, Loopback-Listener, Store und Modell geprüft wurden.
  Benutzer-Ollama wird nicht beendet. Die Wiederherstellung benötigt eine
  eigene Freigabeeinstellung, erlaubt einen Versuch pro Vorfall und prüft API,
  Modelldigest, Residentstatus und Lifecycle.
- **AETHER Manager:** Ein Verbindungsneuaufbau wird nur erwogen, wenn der
  Manager das einzige ausgefallene Ziel ist und Gateway, DNS sowie Internet
  lokal erreichbar sind. Er ersetzt ausschließlich AETHERS HTTP-Verbindung
  und prüft den authentifizierten Gerätestatus. Adapter, DNS, Winsock und
  Windows werden nicht zurückgesetzt.
- Cache-Neuerstellung und Vorschläge für Windows-Problembehandlung, SFC und
  DISM sind Katalogeinträge, werden aber nicht automatisch gestartet. Guardian
  startet Windows nicht automatisch neu und beendet keine fremde Anwendung.
- Der L0–L3-Katalog und Audit-Trail sind implementiert. Der Managed-Action-
  Coordinator erzwingt für registrierte Handler lokale Freigabe, erneute
  Vorbedingungsprüfung, Verifikation und bei reversiblen Aktionen einen
  geprüften Rollback; dieser allgemeine Coordinator ist bisher nur mit
  deterministischen Test-Handlern verbunden.
- Die Windows-Neustartoberfläche verwendet den Restart-Koordinator und den
  separaten UAC-geschützten Maintenance Host. Der Host akzeptiert ausschließlich
  `windows.restart`, zeigt Grund und Wirkung nach dem UAC-Prompt erneut an und
  startet keine fremden Prozesse außer dem fest konfigurierten Windows-
  Neustartbefehl. Seine benötigten Dateien sind im Komponentenmanifest
  SHA-256-gepinnt; diese lokale Entwicklungskette ersetzt keine Release-
  Signatur. Der verifizierte Uninstaller entfernt nur die fest bekannten
  Replay-Ledger-, Lock- und GUID-Tempdateien. Allgemeine L2/L3-Repairhandler
  und eine vollständige Freigabeoberfläche für solche Aktionen sind nicht
  registriert und bleiben damit nicht ausführbar.

## Anwendungshänger und Langzeitgesundheit

Die Prozessprobe erfasst ungefähr alle zwei Sekunden, ob Windows ein sichtbares
Top-Level-Fenster als nicht reagierend meldet. Der Wächter korreliert diese
Proben mit Dauer, CPU, Arbeitsspeicher, Handles, Threads und prozessbezogenem
Datenträger-I/O sowie Windows-Absturz-/Hangereignissen. Niedrige Aktivität über
mindestens 60 Sekunden wird von möglichen längeren Berechnungen mit messbarer
CPU-/I/O-Aktivität unterschieden; wiederholte Hangereignisse und Abstürze
bleiben eigene Befunde. Prozessbezogene Netzwerk-Bytezähler stehen nicht zur
Verfügung und bleiben ausdrücklich unbekannt. Das ist eine begrenzte
Windows-Fensterreaktionsprobe, kein Beweis der Ursache. Fremde Anwendungen
werden niemals automatisch beendet.

Die Langzeitbewertung nutzt verfügbare lokale Speicher-/Prozessverläufe sowie
Windows-Start-, Shutdown-, Standby-/Resume-, unerwartete Shutdown- und
Neustartmarker. Nicht verfügbare Quellen bleiben unbekannt. Ein
Neustartkandidat wird zur Benutzerprüfung erfasst; der Hintergrundwächter kann
nicht sicher feststellen, ob ungespeicherte Arbeit vorliegt, und startet oder
plant Windows niemals selbst neu. Eine interaktive Bestätigung startet den
separaten UAC-geschützten Maintenance Host, der die konkrete Neustartaktion
noch einmal anzeigt und bestätigt haben muss. Die interaktiven Erinnerungsoptionen „Jetzt“,
„Später“, „Heute Nacht“ und „Bis zum nächsten Problem“ sind noch nicht als
Fallaktionen umgesetzt.

## Netzwerkqualität

Die Hintergrundprobe ist begrenzt und periodisch, kein Geschwindigkeitstest.
Sie erfasst verfügbare Adapter, Gateway, DNS, Internet-Erreichbarkeit und bei
aktiviertem AETHER Manager dessen Ziel. Baselines gelten nur für denselben
Adapter und dasselbe Gateway; die Historie ist auf 30 Tage begrenzt. Eine
zuverlässige WLAN-Signal-Zeitreihe, Paketverlustserie, Prozesszuordnung der
Netzwerklast und vollständige VPN-/Adapterwechselhistorie fehlen noch. Der
Ausfall eines einzelnen Ziels erlaubt keine Reparatur des Windows-Netzwerks.

## Phi-Berichte, Oberfläche und offene Grenzen

Guardian zeigt Fälle, Ergebnisse, Netzwerkzusammenfassungen und
Langzeitbelege. Runtime-/Servermaßnahmen werden erst nach verifizierter Wirkung
automatisch geschlossen. Von Phi generierte Eskalationsberichte für schwere
oder unklare Fälle sind noch nicht integriert; technische Befunde bleiben
lokal und evidenzbasiert.

ETW-Aufzeichnungen benötigen eine separate Benutzerfreigabe. Guardian ändert
weder EFI, Bootloader, BCD, Firmware-Starteinstellungen noch die
Windows-Wiederherstellungskonfiguration. Der optionale Windows-Designmanager
ist getrennt; seine aktuellen Bilder haben die neue visuelle Abnahme noch nicht
bestanden und gelten nicht als freigegebene AETHER-Logo-4K-Wallpaper. Siehe
[AETHER Windows-Designpakete](AETHER-WINDOWS-DESIGN.md).
