# AETHER Leistungsmodus

Der Leistungsmodus optimiert ausschließlich AETHER. Er beendet keine fremden
Anwendungen, ändert keine Windows-Dienste, Prozessprioritäten, Affinitäten,
Energiepläne oder Netzwerkeinstellungen und versetzt Windows nicht in Standby.

## Erkennung

Automatisch werden Vordergrund-Vollbild, stabile CPU-/GPU-Last und eine pflegbare
Prozessliste kombiniert. Browser/Videowiedergabe sind standardmäßig ausgeschlossen.
Hohe GPU- oder CPU-Last allein reicht nicht. Eintritt benötigt drei aufeinander
folgende Proben; Austritt benötigt sechs Proben und eine Abkühlphase. Der Nutzer
kann den Modus manuell über Tray oder Einstellung aktivieren sowie eigene
Anwendungen und Ausschlüsse pflegen.

## Eigene Lastreduktion

Im Leistungsmodus pausiert AETHER die Sensorerneuerung, vollständige
Prozess-/Dashboard-Neuinventarisierung, Historienaktualisierung und Guardian-
Tiefen-/Netzwerk-Langzeitprüfungen. Guardian bleibt für die AETHER-eigene
30-Sekunden-Runtime-/Serverzustandsbeobachtung aktiv. Ereignisse werden von 15 auf 60 Sekunden und die allgemeine
Probe von 60 Sekunden auf drei Minuten reduziert. Manager-Synchronisation
wartet bis zu 15 Minuten. AETHER-Animationen werden reduziert. Wenn kein
Intelligence-Auftrag läuft, kann ausschließlich die lease-geprüfte AETHER-
eigene Phi-Runtime beendet werden; Benutzer-Ollama bleibt unangetastet.

Kritische WHEA-/Fehlerbeobachtung und ein bestehender expliziter Intelligence-
Auftrag werden nicht blind beendet. Nach Austritt werden Komponenten nur
gestuft wieder aufgenommen.

## Messung und offene Abnahme

Der Modus ist mit statischen Tests gegen Browser-Vollbild/hohe Last-Fehlklassifikation
und den sicheren VM-Action-Katalog abgedeckt. Der reale Spieltest, Alt-Tab,
randloser Fenstermodus und gemessene Framezeit des Spiels sind offen und müssen
auf einem Rechner mit realem Spiel durchgeführt werden.
