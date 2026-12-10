# Versionsgeschichte

Neueste Version zuerst. Fachanleitungen stehen in `docs`.

## 0.9.0-beta.1 — öffentliche Beta, Veröffentlichung vorbereitet

- Eigener Maintenance-Service mit virtuellem Dienstkonto, begrenztem
  authentifiziertem IPC und eigenem Runtime-Worker.
- Manifestgebundene Programmdateien, Startup-Healthcheck vor dem
  Upgrade-Commit und verifizierte Wiederherstellung beim Updatefehler.
- Konsistenter ImagePath-Vertrag im Client: derselbe reine EXE-Pfad ist mit
  und ohne äußere Quotes zulässig; zusätzliche Argumente und Fremdpfade nicht.
- Kanonische Runtime-Dateiauflösung und Windows-PowerShell-5.1-kompatible
  Manifestverarbeitung; UTF-8-Manifestwriter ohne BOM.
- Maintenance-Testfixture verwendet ihren Apphost auch bei DLL-gehostetem
  Teststart, statt versehentlich den dotnet-Host als Worker zu starten.
- Optionaler lokaler AST-/ARIA-Connector: explizite Discovery, gegenseitig
  bestätigtes Pairing, bestehende ARIA-Anmeldung und geschützter Schlüsselspeicher,
  fünf authentifizierte Statusabfragen, Audit und beidseitiger Widerruf.
  Standalone bleibt Standard; Setup `-AST` oder `/AST` erteilt kein Vertrauen.
- Verständlicher eingeschränkter Intelligence-Modus ohne mitgeliefertes
  Sprachmodell; manuelle Cockpit- und Guardian-Funktionen bleiben verfügbar.
- Setup, Portable und optionaler Server mit SHA-256-Prüfsummen.
  Windows-Binärdateien derzeit nicht code-signiert; keine SignPath-Signierung.
- Keine RC-/Produktionsfreigabe und keine neue pauschale Modell- oder
  Typed-Action-Freigabe.

## 0.7.0-beta.55 — aktueller Installations-Korrekturstand

- Der Local-AI-Assistent akzeptiert nach einer Deinstallation erhaltene,
  eindeutig erkannte Ollama-Metadaten und richtet den AETHER-Herkunftsnachweis
  erneut ein.
- Beliebige fremde Dateien, Blobs oder Manifeste in einem nicht belegten
  Modellspeicher werden weiterhin abgelehnt.
- Der Setup-Fehler „Der vorgesehene AETHER-Modellstore enthält nicht
  zugeordnete Daten“ wird damit für den sicheren Neuenrichtungsfall behoben.

## 0.7.0-beta.54 — veröffentlichte Vorgängerversion

- Deutscher AETHER-Hauptinstaller mit dunklem Retro-Neon-Design,
  vollständiger Optionsführung und konsistentem Beta-54-Versionsstand.
- Der vorhandene qualifizierte Phi-4-Mini-Modellspeicher kann ohne erneuten
  Download eingerichtet und verwendet werden.
- Vorhandenes Benutzer-Ollama bleibt mit eigenem Prozess, Port, Store und
  Konfiguration erhalten. AETHER verwendet bei Bedarf eine getrennte lokale
  Laufzeit.
- Sichere Deinstallation: eindeutig bestätigte AETHER-Dateien werden nach
  bestehendem Vertrag entfernt; fremde oder nicht eindeutig zuordenbare
  Dateien bleiben erhalten. Fehlermeldungen bleiben deutsch und zeigen keine
  rohe PowerShell-Ausnahme.
- Öffentliche README und Produktbilder auf den aktuellen Beta-54-Stand
  überarbeitet.
- Der reale Installations-, Start-, Local-AI- und Deinstallationsweg wurde
  vor Veröffentlichung geprüft.

## 0.7.0-beta.53 — veröffentlichte Vorabversion

- Lokales Windows-Systemcockpit für Systemübersicht, Hardware, Prozesse,
  Leistung, Diagnose und ausgewählte Verwaltungsabläufe.
- AETHER Intelligence verbindet lokale Systeminformationen mit
  strukturierten Claims und zugehörigen Evidence; unbelegte und
  widersprüchliche Claims werden vor der Anzeige abgelehnt.
- Qualifizierter lokaler Phi-4-Mini-Pfad über Ollama nach separater
  Einrichtung, ausdrücklicher Lizenzannahme und erfolgreicher
  System-/Integritätsprüfung.
- Zero-Click Local AI verwendet den qualifizierten lokalen Modellpfad nach
  abgeschlossener Einrichtung automatisch für Fragen.
- Startup- und Branding-Ressourcenvertrag korrigiert; manueller Startup- und
  Branding-Smoke-Test bestanden.
- Widersprüchliche und unbelegte Claims werden abgelehnt; der Validator
  ist keine allgemeine semantische Wahrheitsgarantie.
- Der vorhandene Local-AI-Assistent verwendet das AETHER-Neon-Branding,
  ein eingebettetes kanonisches Logo, dezente Animation und einen
  definierten verschiebbaren Header.
- Der Beta-53-Assistent zeigt ausschließlich den qualifizierten
  Phi-4-Mini-Pfad. Nemotron bleibt abgelehnt beziehungsweise ohne
  Hardwarefreigabe und ist nicht auswählbar.
- Der vollständige Windows-Installer enthält den Assistenten und bietet
  dessen kontrollierten Start nach der Installation an. Modellgewichte
  werden nicht mitgeliefert.
- Portable-, Installer- und separates Serverpaket werden für Beta 53 aus
  demselben Quellstand veröffentlicht. Der optionale Server führt keine
  Modellinferenz aus. Aktuelle Screenshots folgen separat.

## 0.7.0-beta.47 — veröffentlichte Vorabversion

- Sichtbarkeit der Neonrahmen folgt dem tatsächlichen Zustand
  ausgeblendeter Bedienelemente und eingeklappter Navigationsgruppen.
- Beinhaltet den veröffentlichten Hardware-, Prozess- und
  System-Intelligence-Umfang der Beta-47-Vorabversion.

Ältere veröffentlichte Vorabversionen bleiben in ihrer jeweiligen
GitHub-Versionshistorie verfügbar. Lokale Testbuilds und interne
Entwicklungsstände sind hier nicht als Releases aufgeführt.

## 0.7.0-beta.45 — ruhige Neonrahmen und technische Konsolidierung

- Zentrale Neonrahmen mit scharfer Kernkontur, getrenntem innerem/äußerem
  Glow und ruhiger abschaltbarer Atmung ersetzen die umlaufenden
  Panel-Laufspuren in Cockpit, xBar, Diagrammen, Eingaben und Schoner.
- Neun explizite Rahmenzustände, ReducedMotion und kontrollierte Freigabe
  bei Unsichtbarkeit, Minimierung und Unload; Windows Modern bleibt neutral.
- Cockpit-Anordnung, Messwerte, Funktionen, Branding- und Boardanimationen
  bleiben erhalten.
- Kompatible Quellen-/Ergebnis-/Datenschutzgrundlage, additive technische
  Journale sowie korrigierte Ausgabegrenzen und Ressourcenfreigabe.
- Mehrere synthetische Alt-/Neu-Vergleiche, Lifecycle-/DPI-/Bewegungstests;
  keine daraus abgeleitete allgemeine Produktperformancefreigabe.
- Neu revisionierter unsignierter Windows-x64-Installer mit SHA256 für
  eine GitHub-Vorabversion; keine RC- oder Installationsabnahme.

## 0.7.0-beta.38

- Wählbares Windows Modern mit neutralen Desktopfenstern, Diagrammen,
  Gadgets, xBar und Konsolenansichten; Hell-/Dunkelmodus folgt Windows.
- Animiertes System-Schema mit Geräteauswahl statt Neon-Mainframe.
  Bewegung respektiert Sichtbarkeit, Animationsschalter und Windows.
- Im Modern-Modus kein AETHER-Bildschirmschoner; gespeicherte Auswahl
  sperrt auch direkte SCR-Starts und beendet laufende Schonersitzungen.
- Designwechsel nach bestätigtem Neustart; Retro-Neon bleibt Standard.
- Sprachressourcen vorbereitet. Unvollständiges Englisch wird nicht
  angeboten; die Desktopoberfläche bleibt deutsch.
- Synthetische Hell-/Dunkel- und Neon-Regressionsprüfungen sowie
  Screenshots der zentralen Desktopansichten ergänzt.

## 0.7.0-beta.36

### Bedienung und Darstellung

- Funktionen nach Übersicht, Hardware, Diagnose, Wartung, Verwaltung und Hilfe
  gruppiert; aktive Gruppe und Ziel bleiben sichtbar, vorhandene Routen erhalten.
- Mainframezeichnung und Gerätedetails getrennt; Legende ausklappbar.
  Einpassansicht und 75-/100-/125-Prozent-Zoom mit getrenntem Scrollen.
- GPU-Lüfter mit gebogenen Rotorblättern auf der Kühlerseite statt auf der
  schmalen Oberseite; Naben, Ringe und Rotoren in derselben Projektionsebene.
- Stärkerer Glow an Platine, CPU, RAM und GPU mit statischen Vektorhalos.
- Tag-/Nachtmodus in Hauptfenster, Mainframe und Schoner: lokale Uhrzeit
  07–19 Uhr für Tag, sonst Nacht, mit gespeicherter manueller Übersteuerung.
- Schonerstatus und Sekundenanzeige stehen über der Szene statt darüber.

### Aktualisierung und Leistung

- Uhrsekunden unabhängig von Hardwareproben, Uptime zwischen Proben fortgeführt.
- Unveränderte Listenmitgliedschaft wird ohne Zurücksetzen der WPF-Ansicht
  aktualisiert; Gerätauswahl bleibt bei Erscheinungswechsel erhalten.
- Instrumentkanäle je Liveframe zwischengespeichert; keine mehrfachen
  Animationsneustarts bei gleichem Zustand. Unsichtbare Boards halten
  Animation und Readouttimer an; Windows-Animationsfreigabe wird beachtet.
- Neue synthetische Navigations-, Themen-, GPU- und Sekunden-Taktprüfungen.
- Setup, Portable, Server und Intune auf versionsgleichen Stand gebracht.

## 0.7.0-beta.35

### Paketierung und Veröffentlichung

- Setup, Portable-Client und separater Verwaltungsserver vollständig neu gebaut.
- Aktuelles Intune-Win32-Paket aus genau demselben Setup ergänzt, mit
  versionsgleicher Installations-/Erkennungsanleitung und SHA256-Prüfsummen.
- Reproduzierbares Intune-Publishskript mit getrennten, geschützten Ausgaben.
- GitHub-Downloadziel auf die aktuelle Beta gesetzt statt auf Beta 32.

### Darstellung

- AETHER-Logo beim Start und im Dashboard über die eingebettete Ressource
  wiederhergestellt; Dashboardlogo vergrößert und ohne negativen Abstand.
- xBar mit stärkerem Neonrahmen, leuchtender Überschrift und mehrlagigen
  Verlaufskurven. Energiebewegung beachtet den Animationsschalter und Windows.
- Diagnose-, Sensor- und Verwaltungslogik unverändert.

## 0.7.0-beta.34

### Neu

- Stärkerer Neon-Glow in Hauptfenster, Dashboard und Schoner mit
  abschaltbaren Energie- und Pulsanimationen.
- Gemeinsamer Katalog mit 25 Windows-Aktionen, Verfügbarkeitsprüfung,
  begrenzter Konsolenausgabe und Bestätigung vor Systemänderungen.
- Optionale Microsoft-Werkzeuge mit lokalen Start-/Downloadangeboten,
  ohne automatische Installation oder Lizenzannahme.
- HTTPS-Webverwaltung für Gerätefreigabe und Sperre, Heartbeats, Diagnoseberichte,
  Geräterichtlinien, feste Remote-Aufträge und Audit.
- Einzelne Windows- und Treiberupdateangebote mit GUID, Revision und
  Lizenzabgleich vor bestätigter Installation; kein automatischer Neustart.
- Optionaler Windows-Clientdienst mit eigenem Anmelde- und Übertragungs-Opt-in,
  getrennten Änderungsfreigaben und dauerhaft gepufferten Ergebnissen.
- Gerätebezogen freigegebener DNS-Assistent: Cachekorrektur nur bei passendem
  Resolverbefund, erneuter Prüfung und höchstens einem automatischen Auftrag pro Tag.
- Separates selbstenthaltenes Serverpaket mit Dienstinstallationsassistent.

### Entfernt

- Optionale Musikwiedergabe des Bildschirmschoners einschließlich
  Dateiauswahl, WAV-Unterstützung, Lautstärke und gespeicherter Audiokonfiguration.
  AETHER verwendet und verwaltet keine Musikdateien mehr.
- Die frühere Schonerkonfiguration entfällt; `/c` informiert stattdessen,
  dass keine eigenen Einstellungen verfügbar sind. Vollbild und Vorschau
  sowie Windows-Audiogeräteinventar bleiben erhalten.

### Dokumentation

- README auf Produktbeschreibung, Einstieg und aktuelle Grenzen gekürzt.
- Installation, Bedienung, Hardware, Verwaltung, Netzwerk, Datenschutz,
  Server/Client, Intune, Entwicklung und Tests in Fachdokumente getrennt.
- Historische Beschreibungen aus README, Betaanleitung und Übergabe hier
  zusammengeführt. Die frühere Funktionsdatei heißt jetzt `docs/FEATURES.md`.
- Maßeinheiten, Aufbewahrungsregeln und lokale/optionale Datenübertragung
  anhand des Quellcodes korrigiert. Eingebettete Hilfe und Einführungen überarbeitet.
- Dokumentationsübernahme für künftige Builds ergänzt; vorhandene Release-Pakete
  bleiben unverändert.

## 0.7.0-beta.32

### Dokumentation

- Produktbezogene Vergleichsnennungen aus Funktions- und Projektbeschreibungen
  entfernt; tatsächliche optionale Integrationen erhalten.
- Setup und Portable-ZIP auf GitHub veröffentlicht. Dies bleibt der letzte
  veröffentlichte Release.

## 0.7.0-beta.31

### Neu

- Separate Verwaltungs-API und optionaler Server-Clientmodus.
- Geräteanmeldung per Einmalcode, manuelle Freigabe, separates Reporting-Opt-in
  und DPAPI-geschütztes Gerätetoken.
- Stündliche Berichte aus laufendem AETHER; Einzelplatzmodus ohne Managerkontakt.

### Sicherheit

- Loopback als Serverstandard, HTTPS-Pflicht für Netzwerkziele,
  10-MiB-Anfragegrenze, Rate Limits und 90-Tage-Berichtsaufbewahrung.
- Verwaltungsoberfläche und eingerichteter LAN-/Dienstbetrieb fehlen.
  Cockpit-Anmeldung/Reporting noch nicht vollständig manuell geprüft.

## 0.7.0-beta.4

### Dokumentation

- Produktbeschreibung, Arbeitsabläufe, Module und lokale Datenhaltung erweitert.

## 0.7.0-beta.3

### Behoben

- CLIXML-Fehlerstrom zu Klartext inklusive Escapes dekodiert.
- BitLocker-RecoveryPassword-Prüfung nach vollständigem Protektordurchlauf
  statt vorzeitigem Abbruch.
- Gemischtes ZIP nach transienter Dateisperre neu erstellt und per
  vollständigem Datei-/Hashvergleich kontrolliert.
