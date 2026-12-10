# AETHER Update- und Bereinigungsvertrag

Der Windows-Installer unterscheidet bei einer vorhandenen Installation zwischen
**AETHER aktualisieren** und **AETHER sauber neu installieren**. Nur die erste
Option ist vorausgewählt.

## Eigentum und Herkunft

- Eine Installation ist erst nach Marker, Windows-Dateiidentität und
  Installationskontext eindeutig AETHER zugeordnet. Registry-/Dateipfade oder
  Dateinamen allein genügen nicht.
- `aether-store.json`, Manifest-Digest, Modellblobs, Runtime-Lease und
  Prozess-/Listeneridentität begründen die Local-AI-Zuordnung.
- Eine von AETHER ausgeführte offizielle Ollama-Installation erhält zusätzlich
  `aether-ollama-install.json`. Deren Programmdateien werden nur entfernt,
  wenn Signatur, Standardinstallationspfad, AETHER-Herkunft, Beendigung aller
  exakten Prozesse und fehlende Benutzerstore-Fremdnutzung gemeinsam belegt
  sind. Sonst bleiben sie erhalten.
- Unbekannte oder fremde Inhalte werden bei normalem Update, Bereinigung und
  Deinstallation nicht gelöscht. Sie werden als bewahrt gemeldet; die
  AETHER-Deinstallation kann trotzdem erfolgreich sein.
- Benutzer-Ollama, dessen Prozesse, Modelle und Umgebungsvariablen werden bei
  Update und sauberer AETHER-Neuinstallation nicht verändert.

## Update

Vor dem Dateiersatz erstellt `Publish-Beta.ps1` ein SHA-256-/Längenmanifest
aller Paketdateien einschließlich der Setup-Lifecycle-Helfer. Optionale
Managed-Client- und Bildschirmschonerdateien sind als optional gekennzeichnet.
`Aether-InstallationLifecycle.ps1` validiert den dedizierten Installationsroot,
Produktidentität, Reparse-Points, Paketmanifest und freien Speicher. Der
Programmordner muss auf einem lokalen festen Datenträger liegen; Reparse-Points
in seinen Vorfahren oder darunter werden abgelehnt. Unter
`%LocalAppData%\.AetherUpdateRollback\<GUID>` werden die zu ersetzenden
Programmdateien, das neue Paketmanifest und der bestehende AETHER-Datenstand
kopiert und hashgeprüft, bevor Setup fortfährt. Ein exklusiver Lifecycle-Lock
verhindert konkurrierende Setup-/Rollbackläufe. Zustandsübergänge werden vor
dem atomaren Zustandsdatensatz begrenzt auditiert.

Nach dem Dateiersatz startet Setup den neuen Client unter dem ursprünglichen
Benutzerkonto und vor der nachgelagerten Startmenü-Reparatur mit einem
unbeaufsichtigten Health-Probe-Modus. Dieser prüft
Produkt-/Versionsidentität, alle erforderlichen Paketdateien, den gepinnten
Komponentenmanifest-Hash und lesbares Settings-JSON; der Probe ist auf 180
Sekunden begrenzt und verwendet weder LLM noch Netzwerk. Erst nach gültigem
Probe-Ergebnis wird das Upgrade festgeschrieben.

Bei Healthcheck-, Setup- oder Prozessabbruch stellt der Lifecycle nur
manifestierte AETHER-Dateien und den gesicherten Kontodatenstand wieder her.
Neue Paketdateien werden nur entfernt, wenn ihr aktueller Hash dem neuen
Paketmanifest entspricht; bei einem Konflikt bleibt die Datei erhalten und
der Rollback stoppt mit Fehler. Nicht klassifizierte Dateien außerhalb des
Paketbestands bleiben unverändert und werden im Rollbackmanifest aufgeführt.
Programmdateien werden pro Datei über eine geprüfte temporäre Kopie ersetzt;
Settings werden als Verzeichniswechsel wiederhergestellt und der vorherige
fehlgeschlagene Datenstand bleibt im Rollbackverzeichnis erhalten.

Der Maintenance Service wird vor dem Programmdateiersatz nur nach exakter
Pfadzuordnung gestoppt. Nach Installation oder Update prüft der Lifecycle seine
Dateien gegen das Programmdateimanifest und konfiguriert den Dienst mit dem
virtuellen Dienstkonto, automatischem Start, aktiviertem Service-SID und der
festen Recovery-Policy. Der Start wird vor dem Upgrade-Healthcheck verifiziert.
Ein Rollback stellt zuerst die gesicherten Dateien wieder her und startet danach
den Dienst mit der wiederhergestellten Version. Beim Uninstall werden nur ein
exakt dieser Installation zugeordneter Dienst und bekannte Ledgerdateien
entfernt; fremde Registrierungen und unbekannte Dateien bleiben unangetastet.

Für den konkret nachgewiesenen Vor-Service-Stand `0.8.0-beta.1+ce4b2fca5283d3288c65ccb9d032166983cf9030`
mit Dateiversion `0.8.0.1` gilt eine eng begrenzte Recovery-Ausnahme: Zusätzlich
zu den bestehenden Rollbackprüfungen müssen der exakt bekannte Komponentenmanifest-
Hash, EXE-/DLL-Hashes, das gebundene historische Programmmanifest, sämtliche
erforderlichen Programmdateien und alle gepinnten Anwendungskomponenten stimmen.
Dieser Stand enthält keinen Maintenance-Service. Eine bereits vorhandene,
exakt zugeordnete Dienstregistrierung bleibt deshalb gestoppt; sie wird nicht
mit einer nicht vorhandenen historischen EXE gestartet. Andere Versionen und
abweichende oder beschädigte Manifeste erhalten keine Ausnahme. Das folgende
aktuelle Update muss den Dienst regulär installieren und verifizieren.
Bis dahin kann die Registrierung weiterhin auf automatischen Start eingestellt
sein, obwohl die historische Service-EXE fehlt.

Wurde das Settings-Backup bei einem vorangehenden Wiederherstellungsversuch
bereits verschoben, wird der vorhandene wiederhergestellte Datenordner erneut
auf Verknüpfungen und alle gesicherten Längen/Hashes geprüft; fehlende oder
veränderte Einstellungen bleiben ein Fehler.

Lifecycle und lokaler Maintenance-Service-Client vergleichen den kanonischen
vollständigen EXE-Pfad ohne Beachtung der Groß-/Kleinschreibung. Ein einzelnes
vollständiges äußeres Anführungszeichenpaar und äußere Leerzeichen sind zulässig;
zusätzliche Argumente, unvollständige Quotes und Fremdpfade werden abgelehnt.
Der Client akzeptiert keine laufwerksrelativen oder wurzelrelativen Pfade.
Die weiteren Registrierungs- und Integritätsprüfungen bleiben unverändert.

Beim nächsten Setup werden unvollständige Upgradezustände zuerst wiederhergestellt;
der aktuelle Installationsversuch stoppt danach und muss erneut gestartet
werden. Audit-Einträge werden auf höchstens etwa 1 MB begrenzt. Von den
abgeschlossenen Upgrade-/Rollbackzuständen bleiben die drei neuesten erhalten;
aktive oder fehlgeschlagene Wiederherstellungen werden nicht automatisch
gelöscht. Das ältere Programm wird nach dem Restore anhand seiner gesicherten
Hashes und Produkt-/Dateiversion geprüft, ohne einen nicht unterstützten
Altclient-Modus zu starten.

Die historische Rollback-Regression verwendet das bestehende interne
0.8-Releasefixture und den separat qualifizierten, hashgeprüften Runtime-Manifest-
Bestand. Ein alternatives unverändertes historisches Programmverzeichnis kann
über `Verify-ProgramFileRollback.ps1 -HistoricalRelease <Pfad>` angegeben werden.

Der Inno-Setup-Lifecycle-Launcher startet Windows PowerShell 5.1 direkt mit
`-File` und einzeln quotierten Argumenten, damit Pfade mit Leerzeichen und
Lifecycle-Exitcodes erhalten bleiben. Lifecycle-Skripte laden das Utility-Modul
aus dem eigenen `$PSHOME`; ein geerbter PowerShell-7-`PSModulePath` darf
`Get-FileHash` nicht verdecken. Byte-Längen aus den geordneten Manifesteinträgen
werden numerisch über den Dictionary-Schlüssel summiert.

Jeder Aufruf schreibt ein strukturiertes Ergebnis mit Status, Exitcode,
Aktivierungs-/Rollbackzustand und Fehlerdiagnose. Im persistenten
Lifecycle-Ergebnisordner bleiben höchstens 40 Einträge. Die Exitcodes sind:
`20` für einen Lifecycle-Fehler, `21` für einen fehlenden oder nicht schreibbaren
Ergebnisdatensatz, `22` für einen beendeten Zeitüberschreitungsfall und `23` für
einen nicht gestarteten Prozess.

Konfigurationen erhalten `ConfigurationSchemaVersion=1`. Bekannte Einzelwerte
aus Vorgängerversionen werden kontrolliert normalisiert. Nicht lesbares JSON
wird vor dem sicheren Standardzustand mit Zeitstempel als `.invalid-…`
gesichert; gültige andere Profile bleiben außerhalb dieses beschädigten
Dokuments unverändert.

## Saubere Neuinstallation und lokale KI

Der saubere Pfad beendet nur Prozesse mit belegtem AETHER-Installationspfad,
verwendet den vorhandenen Ollama-Lease-/Listener-Vertrag, entfernt die
AETHER-Kontodaten und verifizierte AETHER-Modellgraphdateien und legt danach
aus einem leeren Programmzustand neu an. Ungeklärte Modellstore-Inhalte bleiben
erhalten. Startmenü, Aufgaben, Autostart, Dienste und Programmdateien bleiben
beim Installer/Uninstaller registriert und werden über deren normalen
Vertrag entfernt. Ein lokal installierter `AetherManagerServer` wird nur nach
exaktem Dateiprodukt-/Herstellernachweis gestoppt und entfernt; dann wird auch
sein gesondertes ProgramData-Verzeichnis bereinigt. Ein unverifizierter Dienst
bleibt erhalten und wird in der Vorschau sichtbar.

Setup bietet keine Tiefenbereinigung von Ollama an. Auch bei einer sauberen
Neuinstallation werden ausschließlich nachweislich AETHER-verwaltete
Local-AI-Daten behandelt. Unabhängige Ollama-Installationen, Prozesse,
Umgebungsvariablen und fremde Modellstores bleiben unberührt.

## Sichere Deinstallation

Der Uninstaller trennt AETHER-Programm, Einstellungen/Guardian, Local-AI-
Konfiguration, verifizierte Phi-Dateien und AETHER-eigene Ollama-Komponenten.
Reparse-Points, fremde Herkunft und unbekannte Modelle sperren deren Löschung,
nicht die erfolgreiche Entfernung von AETHER selbst. Benutzer-Ollama wird
weder beendet noch deinstalliert.

Isolierte Regressionen decken Einstellungen/Guardian-Rollback, exact-path
Prozessbeendigung, fremde und unbekannte Modelldaten, nur leere/bekannte
Ollama-Metadaten, bestätigte AETHER-Modellgraphlöschung und die Ablehnung einer
breiten Ollama-Bereinigung ab.
