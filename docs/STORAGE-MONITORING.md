# AETHER Datenträgerüberwachung

## Bestätigte Root-Cause-Spur

Der externe USB-CD-Fehler wurde in diesem Entwicklungslauf nicht an realer
Hardware reproduziert: Der Rechner meldet kein optisches PnP-/CIM-Gerät.
Statischer und synthetischer Befund: Zwei allgemeine, zyklische Storage-Pfade
gaben dem Gerät **vor jeder Klassifikation** eine aktive Abfrage frei.

- `EventMonitor.ReadAsync` fragte alle Instanzen von
  `Win32_PerfFormattedData_PerfDisk_PhysicalDisk` alle 15 Sekunden ab.
- `HardwareSensors` öffnete LibreHardwareMonitor mit `IsStorageEnabled=true`;
  `hardware.Update()` lief im etwa zweisekündigen Cockpit-Sample.

Damit ist die unbeabsichtigte Berührung optischer Geräte im produktiven
Codepfad belegt. Welcher der beiden Provider auf welcher USB-CD-Firmware den
Medienwechsel auslöst, ist ohne externe Hardware nicht weiter isolierbar. Die
beiden unklassifizierten Zykluszugriffe wurden entfernt. Ein Realtest bleibt
deshalb ausdrücklich offen; er darf nicht als bestanden bezeichnet werden.

## Gemeinsamer Gerätevertrag

`StorageDevicePolicy` klassifiziert anhand von `BusType`, `MediaType`,
`DeviceType`, `DriveType`, PnP-Klasse, Interface und Removable. Textmuster sind
nie der alleinige Vertrag. Freigegebene aktive Massenspeicher benötigen einen
bekannten SSD/HDD-Medientyp und unterstützten NVMe-/SATA-/SAS-/SCSI-/USB-Bus.
Unbekannte Medien bleiben fail-closed.

CD-ROM, DVD, Blu-ray, virtuelle optische Laufwerke, Kartenleser ohne Medium und
ungeklärte Wechselmedien erhalten nur die passive Inventarisierung: Name,
Gerätetyp, Bus, Verbindung, PnP-/Windows-Status und – sofern Windows sie ohne
Medienzugriff meldet – Bereit/Nicht-bereit. Sie werden nicht an
`Get-StorageReliabilityCounter`, SMART/smartctl, LHM-Storage-Update oder aktive
Temperatur-/Verschleißabfragen übergeben.

## Inventar der betroffenen Pfade

| Abfrage | Zweck | Intervall | Vertrag |
|---|---|---|---|
| `EventMonitor`: Win32 PerfDisk | Disk-I/O-Diagramme | 15 s, vormals | Entfernt; optische Instanzen nicht mehr allgemein abgefragt |
| LibreHardwareMonitor Storage | Sensoren/Temperaturen | ca. 2 s, vormals | Storage-Provider aus zyklischer Eröffnung entfernt |
| `HardwareCimReader` Reliability | manuelle Storage-Health | Benutzerpfad | Get-PhysicalDisk passiv; Reliability erst pro klassifiziertem Gerät |
| `HardwareStorageHealth` smartctl | SMART-/NVMe-Health | Benutzerpfad | Bus/Medium vom Physical-Disk-Elternobjekt muss aktiv freigegeben sein |
| `WindowsProbe` | lesender Windows-Status | Probe | Optical/unknown nur passive Statuszeile; kein Reliability Counter |
| `HardwareTopology` PnP/Win32 DiskDrive | Geräteinventar | Snapshot | Passiv; CDROM kann gezeigt, wird im Schoner ausgeschlossen |
| `NativeMetrics` / `IntelligenceFabricDesktop` DriveInfo | lokale Volumes/Freiraum | 2 s bzw. Snapshot | Nur `DriveType.Fixed`; optische Medien werden nicht geöffnet |
| AETHER Local AI `DriveInfo` | Platzprüfung des Modellstores | Einrichtungsaktion | Konkretes lokales Store-Volume, kein Medien-Scan |

Guardian konsumiert dieselbe klassifizierte Storage- und Hardwarehistorie; es
gibt keinen zweiten freigegebenen Guardian-SMART-Pfad. AETHER Intelligence
verwendet für physische Storagebelege denselben `HardwareCimReader`-Vertrag.

## Benutzereinstellung

„Datenträgerüberwachung“ bietet:

- **Automatisch**: geeignete bekannte SSD/HDD, einschließlich eindeutig als
  Massenspeicher erkennbarem USB-SSD/HDD.
- **Nur interne Massenspeicher**: USB-/wechselbare Geräte nur passiv.
- **Deaktiviert**: keine aktive Storage-Health-Abfrage.

Optische und ungeeignete Wechselmedien bleiben in allen drei Modi nur passiv.
Ein längeres Intervall ist kein Ersatz für diesen Gerätefilter.

## Regression und offener Realtest

Synthetische Regressionen decken NVMe, SATA-SSD/HDD, USB-SSD/HDD, USB-CD/DVD,
virtuelle/ATAPI-Laufwerke, Kartenleser ohne Medium, unbekannte Wechselmedien,
`DriveType=5`, internen Modus und Deaktivierung ab. Für externe Abnahme ist ein
USB-CD-Laufwerk mit wiederholtem Einlegen, Lesen, Auswerfen und Medienwechsel
über mehrere frühere 15-/60-Sekunden-Intervalle erforderlich. Bis dahin bleibt
die reale Hardwarevalidierung offen.
