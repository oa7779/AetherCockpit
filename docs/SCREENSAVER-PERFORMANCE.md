# AETHER Bildschirmschoner – Ressourcenbudget

## Bestätigter Root Cause

Der frühere `/p`-Pfad öffnete denselben `SaverWindow`- und
`HardwareBoardView`-Baum wie der Vollbildmodus und startete zusätzlich
`SaverSession.PollAsync`. Wurde kein Cockpit-Livefeed gefunden, las der Pfad
`HardwareTopology.ReadAsync` und baute die vollständige Hardwareillustration.
Auch die kleine Windows-Vorschau besaß damit Neon-/Hintergrundanimationen,
einen Anzeige-Puls, vollständige Monitorlogik und die Mainboard-Szene.

Vorhermessung im synthetischen STA-Harness (24 logische Kerne, WPF Render Tier
2, Windows-Animationen aktiv):

- Mainboard-Szene sichtbar: 142,5 % eines Kerns, 223 MiB private Bytes,
  Median 16,69 ms / p95 20,85 ms der `CompositionTarget`-Intervalle.
- Dieselbe Szene kollabiert: 1,0 % eines Kerns.

Die Messung belegt einen teuren vollständigen Animations-/WPF-Visualbaum, nicht
eine benötigte Hardwareabfrage in der Vorschau. Die betroffene reale
Windows-Auswahloberfläche und die konkret gemeldete Maschine waren in diesem
Lauf nicht verfügbar.

## Modusvertrag

`/p` startet jetzt ausschließlich `SaverPreviewWindow`: einen kompakten
`FrameworkElement`-Zeichenbaum, 20-FPS-Dispatcher-Timer, statische eingefrorene
Brushes/Pens, einmalig kleinskaliert dekodiertes AETHER-Logo und direkte Linien/
Flächen über `DrawingContext`. Es gibt keinen `SaverSession`, keinen
`HardwareBoardView`, kein Guardian, keinen Sensor-/Storage-/Netzwerk-/Ollama- oder
Serverpfad und keinen Mainboard-Livefeed. Das Fenster beendet Timer und
Bitmapreferenz, sobald das Host-HWND verschwindet.

`/c` zeigt die Minimalinformation direkt. Es lädt weder den Vollbildrenderer noch
WPF-Neon-Ressourcen, Hardware, Local AI oder Netzwerk.

`/s` ist die einzige Instanz, die den vollständigen Mainboard-Renderer lädt.
Eine benannte lokale Mutexsitzung verhindert konkurrierende Vollbildrenderer.
Live-Systemdaten sind standardmäßig aus und werden nur bei ausdrücklich
aktivierter Einstellung gelesen. Eine Polloperation je Sitzung wird für alle
Monitore geteilt; ohne Live-Modus findet keine Hardware-/Netzwerkabfrage statt.

## Visuelle Wiederherstellung

Der Vollbildrenderer wurde gegen den unveränderten Git-HEAD-Stand
`8d0b2a69090e1f372514857bb0b9e98cfd0500fe` wiederhergestellt. Die Referenz und
der korrigierte Stand wurden jeweils als reale 3840 × 2160-Aufnahme erzeugt:

- `artifacts/screensaver-regression/reference-head.png`
- `artifacts/screensaver-regression/reference-head.4k.png`
- `artifacts/screensaver-regression/restored-fullscreen.png`
- `artifacts/screensaver-regression/restored-fullscreen.4k.png`

Beide 4K-Aufnahmen haben exakt 3840 × 2160 Pixel und zeigen denselben sichtbaren
Umfang. Der wiederhergestellte Hauptbaustein besitzt keinen `BitmapCache`, keine
960-Pixel-Spiegelszene und keine reduzierte Animation. Jeder Monitor erhält
einen eigenen vollständigen `HardwareBoardView`.

Bestätigte Vollkomponenten:

- Mainboard, CPU, GPU, RAM, Netzwerk, Datenträger, Audio und Controller
- Livewerte für CPU, RAM, GPU, Download, Upload und CPU-Temperatur
- Komponenten-Instrumente und rotierende Sensor-/Temperaturwerte
- alle Datenflussrouten, CPU-Lüfter und drei GPU-Lüfter
- binärer Szenenlauf, Rasterbewegung, Horizon-Glow und Farbanimationen
- Sky-, Route-, Binary-, Indicator- und Scene-Drift-Animation
- AETHER-Brand, Neonrahmen, Headerdrift, Uhr und Status-/Diagnosetext
- 4K-Vektorlayout, Portrait/Ultrawide/8K-Geometrie und gleichwertige Mehrmonitoransicht

Zurückgebaut wurden ausschließlich die Qualitätsverluste des Zwischenstands:

- `BitmapCache(0.25)` im Board
- vier Flows statt vollständiger Routen
- ein Fan statt aller Lüfter
- abgeschaltete Binary-/Sky-/Route-/Indicator-/Horizon-Animationen
- 960-Pixel-Spiegelszene und reduzierte Sekundärmonitor-Overlays
- automatische visuelle Inhaltsreduktion durch Performancestufen

Der Korrigierungslauf bestand mit 5915 Assertions. Dies ist ein visuelles
Regressions-Gate, noch keine Aussage, dass das 60-FPS-Performanceziel erreicht
oder auf der realen Windows-Auswahloberfläche abgenommen wurde.

## Profile

Die Einstellungen bieten `Automatisch`, `Energiesparend`, `Ausgewogen` und
`Flüssig`:

- Energiesparend: 15 FPS, keine dauerhaften Szenenanimationen, Live-Refresh bei
  Bedarf 10 Sekunden.
- Ausgewogen: 30 FPS, Animationen aktiv, Live-Refresh bei Bedarf vier Sekunden.
- Flüssig: höchstens 60 FPS, Live-Refresh bei Bedarf zwei Sekunden.

Software-Rendering oder Akkubetrieb beeinflussen die Zeitsteuerung des
Hintergrund-/Brandpfads. Das Profil darf keine Board-Komponente, keinen
Livewert, keine Instrumentenfläche und keine Monitorinstanz entfernen. Die
vollständigen Board-Animationen bleiben erhalten. 4K-Wallpaper werden nicht im
Bildschirmschoner geladen.

Frühere Zahlen aus dem reduzierten Zwischenstand sind kein Nachweis für den
wiederhergestellten Vollbildinhalt und werden nicht als Ergebnis fortgeführt.
Die neue Messreihe muss mit dem vollständigen Renderer erneut Durchschnitt,
p95, p99, schlechtestem Frame, ausgelassenen Frames, CPU, GPU soweit messbar,
RAM, Handles und Allokationen erfassen. Die Werte sind eine lokale Baseline,
kein freigegebenes Performance-SLA. Sie ändern sich mit Auflösung, Treiber,
visueller Szene und Systemlast. GPU-Auslastung und GPU-Speicher wurden in diesem Lauf nicht separat über
PIX/PresentMon zugeschnitten. Der mitgelieferte PresentMon 2.6.0 wurde gegen den
echten Vollbildprozess versucht; Windows verweigerte die ETW-Sitzung ohne
Administrator-/Performance-Log-Users-Rechte. Diese Metriken werden daher nicht
als bestanden ausgegeben.

## Vorschau-Nachhermessung

Ein gehosteter echter `/p`-Prozess wurde fünfmal gestartet und ordnungsgemäß
beendet. Beobachtete Zeit bis zur Attached-Child-Erkennung: 335,6 bis 447,4 ms
(späterer separater Lauf: 431,2 ms). Der maximale Working Set eines Laufs lag
zwischen 85,0 und 113,4 MiB, Handles zwischen 439 und 589. Diese Zahlen messen
das Attach, nicht garantiert den ersten vollständig präsentierten Pixel und
nicht den nativen Windows-Auswahldialog. Es blieben keine Preview-Prozesse.

`/c`: Konfigurationsdialog in 121,2 ms sichtbar und sauber beendet.

`/s`: zwei reale Monitorausgaben entsprachen ihren physikalischen DWM-Rechtecken;
Schließen eines Fensters beendete den Prozess. Gemeinsame Simulation und ein
Livefeed pro Sitzung vermeiden eine doppelte Sensorabfrage. Im Mehrmonitorbetrieb
besitzt jede Anzeige den vollständigen animierten Board-Baum in nativer
Monitorauflösung; der synthetische Sekundärmonitor wurde im Regressionstest
zusätzlich gegen Board-, Routen-, Button- und Cacheumfang geprüft.

## Dynamisches Budget und Guardian

Ein einziger globaler Performance-Monitor je Vollbildsitzung sammelt FPS,
p95-Framezeit, normalisierte Prozess-CPU, Working Set, private Bytes,
Handles/Threads und GC-Generationenzähler. Eine Budgetverletzung darf nicht
durch Abschalten sichtbarer Komponenten behoben werden. Weitere technische
Optimierung erfolgt erst nach Reproduktion der vollständigen Szene und
Profiling der jeweiligen Frameursache. Guardian erhält nur die diagnostischen
Belege. Keine Windows-Energie-, GPU-, Treiber- oder Fremdprozessaktion wird
ausgeführt.

Das optionale Overlay zeigt nur auf Wunsch FPS, p95, CPU, privaten Speicher und
Qualitätsstufe. Normales Per-Frame-Logging findet nicht statt; aggregierte
Diagnostik ist optional.

## Multicore

Es wurde kein Multicore-Simulationsthread hinzugefügt: Die Messung zeigt, dass
die Vorschaublockade primär unnötige Initialisierung und einen animierten
WPF-Baum betraf. Entfernen dieser Arbeit reduzierte den kritischen Pfad stärker
als ein zusätzlicher Thread. Vorhandene I/O-/Boardfeed-/Hardwarearbeit bleibt
abbrechbar außerhalb des UI-Threads. Weitere Parallelität wird erst zugelassen,
wenn eine konkrete, messbare Arbeitsmenge das extra Threading und den Speicher
rechtfertigt.

## Noch offen

- Realtest des Windows-Bildschirmschoner-Auswahldialogs auf der ursprünglich
  betroffenen Maschine einschließlich wiederholtem Dialogwechsel und
  Task-Manager-Beobachtung.
- GPU-/GPU-Speicher-Trace mit geeignetem lokalisierbarem Werkzeug.
- Referenzmessung auf einer schwächeren Maschine; Grenzwerte dürfen daraus
  abgeleitet, aber nicht geschätzt werden.
- Vollständige 60-FPS-Messung mit Durchschnitt, p95, p99, schlechtestem Frame,
  ausgelassenen Frames, CPU/GPU, RAM, Handles und Allokationen; Inhaltsverlust
  ist als Optimierung ausgeschlossen.
- Visuelle Abnahme auf den physischen Mehrmonitoren, nicht nur im synthetischen
  Rastertest.
- Windows-CI des aktuellen, noch uncommitteten Arbeitsstands und sauberer
  Working Tree.
