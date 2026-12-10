# AETHER Virtuelle Computer

Der Bereich **Virtuelle Computer** unterstützt 0.8 zunächst die offizielle
lokale Hyper-V-PowerShell-Schnittstelle. Er liest Name, ID, VM-State,
Prozessorzahl, zugewiesenen Speicher, Betriebszeit, Generation, letzten
Prüfpunkt und Netzadapterstatus. VirtualBox, VMware und WSL werden derzeit nur
als installierte CLIs passiv erkannt; es gibt keine Manipulation ihrer privaten
Dateien.

## Katalogisierte Aktionen

Nach Auswahl und separater Bestätigung:

- Start
- kontrolliertes Herunterfahren (`Stop-VM -Force:$false`)
- Speichern/Fortsetzen/Pausieren
- Prüfpunkt
- VM-Verbindung

Keine Aktion verwendet `Stop-VM -TurnOff`; laufende VMs werden nicht
automatisch beendet. Prüfpunkte, RAM-, Festplatten-, Switch- oder
Replikationsänderungen sind nicht automatisiert. Hyper-V-Features werden nicht
installiert.

Guardian darf Hyper-V-Zustände neu einlesen und Fälle bilden; automatische
Änderungen an VM, Prüfpunkten, Speicher, Datenträgern oder Switches sind nicht
freigegeben. Ein echter Hyper-V-Host war für die lokale RC-Erzeugung nicht
vorhanden/nachgewiesen; reale Start-, Shutdown-, Speichern-/Fortsetzen- und
Prüfpunktabnahme bleibt offen.
