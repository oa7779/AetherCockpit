using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SystemCockpit.Services;

namespace SystemCockpit.Controls;

public partial class HardwareBoardView
{
    private const double BoardWidth = 1320;
    private const double BoardHeight = 760;
    private void DrawPrecisionBoard(BoardSnapshot snapshot)
    {
        DriveCount = Find("storage").Devices.Count(IsDrive);
        var drives = Find("storage").Devices.Where(IsDrive).ToArray();
        var peripherals = _screensaverLayout ? Array.Empty<(BoardGroup group, BoardDevice device)>() : Groups
            .SelectMany(group => group.Devices.Select(device => (group, device)))
            .Where(item => HardwareTopology.IsIllustratedPeripheral(item.device))
            .OrderByDescending(item => item.device.InUse == true)
            .ThenByDescending(item => item.device.Preferred)
            .ThenBy(item => item.group.Key, StringComparer.Ordinal)
            .ThenBy(item => item.device.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var driveRows = (int)Math.Ceiling(drives.Length / 6d);
        var peripheralRows = (int)Math.Ceiling(peripherals.Length / 4d);
        var driveExtent = driveRows == 0 ? 0 : 90 + (driveRows - 1) * 82;
        BoardCanvas.Width = BoardWidth;
        BoardCanvas.Height = BoardHeight + driveExtent + peripheralRows * 84;
        BoardCanvas.Background = new SolidColorBrush(Color.FromRgb(5, 11, 8));
        BoardSurface = new Rect(0, 0, BoardCanvas.Width, BoardCanvas.Height);
        BoardTitleText.Text = SkinCatalog.IsModern
            ? DesktopText.Get("Board.SystemSchemaTitle") : "AETHER // SYSTEM BOARD";
        BoardDescriptionText.Text = SkinCatalog.IsModern
            ? DesktopText.Get("Board.SystemSchemaDescription")
            : "Präzises Platinenlayout; erkannte Geräte und Messwerte werden getrennt von schematischen Leiterbahnen angezeigt.";

        AddText("AETHER / SYSTEM BOARD", 50, 10, AetherActivityPalette.CpuBrush, 18, 430);
        AddText(snapshot.Board, 50, 29, Ink("#93A99A"), 10, 850);

        var pcb = new Border
        {
            Width = 1220,
            Height = 670,
            Background = Ink("#08130E"),
            BorderBrush = Ink("#2B6543"),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(8),
            Tag = "pcb-base",
            IsHitTestVisible = false
        };
        Place(pcb, 50, 52);
        var inner = new Border
        {
            Width = 1192,
            Height = 642,
            Background = Brushes.Transparent,
            BorderBrush = Ink("#173B29"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Tag = "pcb-inner-layer",
            IsHitTestVisible = false
        };
        Place(inner, 64, 66);

        DrawTraces();
        DrawMountingPoints();
        DrawVrm();
        DrawCpu();
        DrawMemory();
        DrawPcie();
        DrawChipset();
        DrawStorageConnectors();
        DrawIoEdge();
        DrawDisplayPorts();
        DrawZoneButtons();

        if (drives.Length > 0)
        {
            var y = BoardHeight + 3;
            AddText("WINDOWS-ERMITTELTE LAUFWERKE  /  Inventar, keine Platinenpositionen",
                58, y, Ink("#A8BBAE"), 10, 1000);
            for (var index = 0; index < drives.Length; index++)
                DrawDriveCard(drives[index], index, y + 17);
        }

        if (peripherals.Length > 0)
        {
            var y = BoardHeight + driveExtent;
            AddText("WINDOWS-ERMITTELTE PERIPHERIE", 58, y, Ink("#A8BBAE"), 10, 1000);
            for (var index = 0; index < peripherals.Length; index++)
                DrawPeripheralCard(peripherals[index].group, peripherals[index].device, index, y + 17);
        }

        if (_screensaverLayout && _viewportAspect > 0)
        {
            var width = Math.Max(BoardCanvas.Width, BoardCanvas.Height * _viewportAspect);
            var height = Math.Max(BoardCanvas.Height, width / _viewportAspect);
            var offsetX = (width - BoardCanvas.Width) / 2;
            var offsetY = (height - BoardCanvas.Height) / 2;
            foreach (UIElement child in BoardCanvas.Children)
            {
                var left = Canvas.GetLeft(child);
                var top = Canvas.GetTop(child);
                Canvas.SetLeft(child, (double.IsFinite(left) ? left : 0) + offsetX);
                Canvas.SetTop(child, (double.IsFinite(top) ? top : 0) + offsetY);
            }
            BoardCanvas.Width = width;
            BoardCanvas.Height = height;
            BoardSurface = new Rect(0, 0, width, height);
        }
    }

    private void DrawTraces()
    {
        var quiet = Ink("#1C422D");
        var routes = new[]
        {
            new[] { new Point(400, 290), new Point(400, 170), new Point(350, 170), new Point(350, 150) },
            new[] { new Point(675, 300), new Point(730, 300), new Point(730, 235), new Point(775, 235) },
            new[] { new Point(550, 432), new Point(550, 485), new Point(465, 485), new Point(465, 530) },
            new[] { new Point(670, 430), new Point(730, 430), new Point(730, 485), new Point(865, 485) },
            new[] { new Point(440, 320), new Point(330, 320), new Point(330, 355), new Point(190, 355) },
            new[] { new Point(660, 335), new Point(835, 335), new Point(835, 410), new Point(1070, 410) },
            new[] { new Point(585, 442), new Point(585, 485), new Point(1000, 485), new Point(1000, 555) }
        };
        foreach (var route in routes)
            AddPolyline(route, quiet, 1.2, "board-trace");

        foreach (var (index, route) in routes.Select((route, index) => (index, route)).Where(item => item.index is 1 or 2 or 5))
        {
            var impulse = AddPolyline(route, index == 1 ? AetherActivityPalette.CyanBrush :
                AetherActivityPalette.CpuBrush, 1.6, "board-impulse:" + index);
            impulse.StrokeDashArray = [1.5, 18];
            impulse.Opacity = .82;
            _flows.Add(impulse);
        }
        foreach (var (x, y) in new[] { (400d, 170d), (730d, 235d), (465d, 530d), (865d, 485d), (190d, 355d), (1070d, 410d) })
            AddEllipse(x - 3, y - 3, 6, 6, Ink("#102719"), Ink("#3A8153"), "board-node");
    }

    private void DrawMountingPoints()
    {
        foreach (var (x, y) in new[] { (76d, 78d), (1244d, 78d), (76d, 692d), (1244d, 692d) })
        {
            AddEllipse(x - 7, y - 7, 14, 14, Ink("#07100B"), Ink("#55735F"), "mounting-ring");
            AddEllipse(x - 2, y - 2, 4, 4, Ink("#52675A"), Brushes.Transparent, "mounting-hole");
        }
        for (var index = 0; index < 12; index++)
            AddEllipse(116 + index * 22, 678, 3, 3, Ink("#315A3E"), Brushes.Transparent, "via");
    }

    private void DrawVrm()
    {
        AddText("VRM / POWER", 174, 122, Ink("#9DAFA2"), 10, 210);
        for (var index = 0; index < 7; index++)
        {
            var x = 170 + index * 25;
            AddRect(x, 150, 18, 53, Ink("#101C14"), Ink("#31573B"), "vrm-choke");
            AddRect(x + 3, 156, 12, 41, Ink("#17251A"), Ink("#527348"), "vrm-core");
        }
        for (var index = 0; index < 8; index++)
            AddRect(164 + index * 26, 212, 19, 8, Ink("#1C3020"), Ink("#405D3D"), "vrm-capacitor");
        AddRect(148, 139, 214, 93, Brushes.Transparent, Ink("#25432D"), "vrm-zone");
    }

    private void DrawCpu()
    {
        AddText("CPU SOCKET", 442, 174, AetherActivityPalette.CpuBrush, 10, 205);
        AddRect(420, 205, 260, 235, Ink("#0B1710"), Ink("#42744B"), "cpu-socket");
        AddRect(440, 225, 220, 195, Ink("#101E14"), Ink("#345C3C"), "cpu-retainer");
        AddRect(474, 259, 152, 126, Ink("#07100B"), Ink("#5B9562"), "cpu-package");
        for (var index = 0; index < 12; index++)
        {
            var offset = 482 + index * 12;
            AddRect(offset, 250, 4, 7, Ink("#668A51"), Brushes.Transparent, "cpu-pin");
            AddRect(offset, 387, 4, 7, Ink("#668A51"), Brushes.Transparent, "cpu-pin");
            AddRect(465, 266 + index * 9, 7, 4, Ink("#668A51"), Brushes.Transparent, "cpu-pin");
            AddRect(628, 266 + index * 9, 7, 4, Ink("#668A51"), Brushes.Transparent, "cpu-pin");
        }
        _cpuCoreBrush = new SolidColorBrush(AetherActivityPalette.CpuColor);
        _cpuCore = AddRect(513, 295, 74, 54, _cpuCoreBrush, Ink("#72FF8D"), "cpu-core");
        AddText("AETHER", 520, 311, Ink("#07100B"), 10, 62, FontWeights.Bold);
        AddText("THERMAL ZONE / NO LIVE LOAD", 444, 400, Ink("#687F6F"), 8, 220);
    }

    private void DrawMemory()
    {
        AddText("MEMORY CHANNELS", 764, 122, Ink("#BBAE78"), 10, 220);
        var group = Find("ram");
        for (var slot = 0; slot < 4; slot++)
        {
            var x = 780 + slot * 48;
            AddRect(x, 158, 36, 264, Ink("#0D1810"), Ink("#566143"), "ram-slot");
            AddRect(x + 5, 170, 26, 226, Ink("#172316"), Ink("#546B3C"), "ram-board");
            for (var chip = 0; chip < 7; chip++)
                AddRect(x + 9, 178 + chip * 29, 18, 20,
                    group.Devices.Count > 0 ? Ink("#23341E") : Ink("#111A12"),
                    group.Devices.Count > 0 ? Ink(group.Accent) : Ink("#39483A"), "ram-chip");
            AddRect(x + 7, 403, 22, 7, Ink("#B79C58"), Brushes.Transparent, "ram-contact");
        }
    }

    private void DrawPcie()
    {
        AddText("PCI EXPRESS / EXPANSION", 310, 476, Ink("#97AA9B"), 10, 350);
        for (var slot = 0; slot < 3; slot++)
        {
            var y = 520 + slot * 34;
            AddRect(310, y, 500, 17, Ink("#09120D"), Ink("#3C6345"), "pcie-slot");
            AddRect(324, y + 5, 452, 7, Ink("#101C13"), Ink("#334D36"), "pcie-lane");
            for (var contact = 0; contact < 18; contact++)
                AddRect(330 + contact * 24, y + 4, 12, 2, Ink("#8A7445"), Brushes.Transparent, "pcie-contact");
        }
        if (Find("gpu").Devices.Count > 0)
        {
            AddRect(844, 520, 22, 77, Ink("#26372A"), Ink("#8A9B6C"), "gpu-card-edge");
            AddRect(866, 520, 76, 77, Ink("#132019"), Ink("#4F7C58"), "gpu-card");
            AddText("GPU", 883, 550, Ink("#9DCBA6"), 10, 55, FontWeights.SemiBold);
        }
    }

    private void DrawChipset()
    {
        AddText("CHIPSET", 884, 468, Ink("#9CA99E"), 9, 130);
        AddRect(884, 490, 112, 82, Ink("#0B1710"), Ink("#426448"), "chipset-package");
        AddRect(902, 508, 76, 46, Ink("#142017"), Ink("#35533A"), "chipset-die");
        for (var pin = 0; pin < 8; pin++)
        {
            AddRect(892 + pin * 12, 482, 4, 7, Ink("#75845B"), Brushes.Transparent, "chipset-pin");
            AddRect(892 + pin * 12, 573, 4, 7, Ink("#75845B"), Brushes.Transparent, "chipset-pin");
        }
    }

    private void DrawStorageConnectors()
    {
        AddText("M.2 / SATA", 1024, 476, Ink("#9CA99E"), 9, 160);
        for (var slot = 0; slot < 2; slot++)
        {
            var y = 500 + slot * 42;
            AddRect(1020, y, 177, 19, Ink("#101C13"), Ink("#486449"), "m2-slot");
            AddRect(1030, y + 5, 150, 8, Ink("#17281B"), Ink("#32523A"), "m2-lane");
            AddRect(1180, y + 3, 7, 12, Ink("#B69B5B"), Brushes.Transparent, "m2-contact");
        }
        for (var port = 0; port < 3; port++)
            AddRect(1060 + port * 48, 600, 35, 18, Ink("#121D14"), Ink("#546446"), "sata-port");
    }

    private void DrawIoEdge()
    {
        AddText("REAR I/O", 74, 264, Ink("#91A196"), 9, 130);
        for (var row = 0; row < 5; row++)
        {
            var y = 292 + row * 53;
            AddRect(72, y, 74, 42, Ink("#101913"), Ink("#38533C"), "io-shield");
            for (var port = 0; port < 2; port++)
                AddRect(81 + port * 29, y + 9, 20, 23, Ink("#07100B"), Ink("#526D54"), "io-port");
        }
        AddText("NETWORK  /  USB  /  AUDIO  /  PERIPHERALS", 158, 624, Ink("#6F8273"), 8, 450);
    }

    private void DrawDisplayPorts()
    {
        AddText("DISPLAY / I/O", 1042, 122, Ink("#91A196"), 9, 190);
        AddRect(1040, 151, 174, 138, Ink("#0D1811"), Ink("#35543A"), "display-zone");
        for (var row = 0; row < 3; row++)
            AddRect(1060, 170 + row * 34, 50, 20, Ink("#07100B"), Ink("#4C684F"), "display-port");
        AddRect(1126, 170, 68, 87, Ink("#101B13"), Ink("#354C38"), "header-zone");
        for (var pin = 0; pin < 4; pin++)
            AddEllipse(1138 + pin * 14, 183, 5, 5, Ink("#65764E"), Brushes.Transparent, "header-pin");
    }

    private void DrawZoneButtons()
    {
        AddZoneButton(Find("cpu"), 470, 357, 160, 37);
        AddZoneButton(Find("ram"), 780, 424, 180, 34);
        AddZoneButton(Find("gpu"), 360, 615, 300, 98);
        AddZoneButton(Find("controller"), 874, 585, 142, 34);
        AddZoneButton(Find("storage"), 990, 620, 228, 98);
        AddZoneButton(Find("monitor"), 1040, 297, 174, 34);
        AddZoneButton(Find("network"), 155, 292, 168, 34);
        AddZoneButton(Find("usb"), 155, 345, 168, 34);
        AddZoneButton(Find("sound"), 155, 398, 168, 34);
        AddZoneButton(Find("other"), 155, 451, 168, 34);
    }

    private void AddZoneButton(BoardGroup group, double x, double y, double width, double height)
    {
        var accent = group.Devices.Count > 0 ? Ink(group.Accent) : Ink("#425748");
        var live = new TextBlock
        {
            Text = BoardComponentReadings.Describe(group.Key, _lastFrame),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 8,
            Foreground = Ink("#8DA293"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Tag = "component-live:" + group.Key
        };
        _componentReadings[group.Key] = live;
        var text = new StackPanel { Margin = new Thickness(5, 2, 5, 1) };
        text.Children.Add(new TextBlock
        {
            Text = $"{DesktopText.Get("Board.Category." + group.Key)}  /  {group.Devices.Count}",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 9,
            FontWeight = FontWeights.SemiBold,
            Foreground = accent,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        text.Children.Add(live);
        FrameworkElement content = text;
        if (group.Key is "gpu" or "storage")
        {
            var readout = new Grid { Height = 90, Margin = new Thickness(0, 3, 0, 0) };
            readout.Children.Add(text);
            var dial = new Grid { Visibility = Visibility.Collapsed, Tag = "component-dial:" + group.Key };
            dial.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(87) });
            dial.ColumnDefinitions.Add(new ColumnDefinition());
            var gauge = new NeonGauge { Width = 87, Height = 87, Accent = accent };
            dial.Children.Add(gauge);
            var name = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11,
                Foreground = Ink("#DEE6EC"), MaxHeight = 48, TextTrimming = TextTrimming.WordEllipsis };
            var value = new TextBlock { FontSize = 16, Foreground = AetherActivityPalette.CpuBrush,
                FontFamily = new FontFamily("Consolas") };
            var detail = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            detail.Children.Add(name);
            detail.Children.Add(value);
            Grid.SetColumn(detail, 1);
            dial.Children.Add(detail);
            readout.Children.Add(dial);
            _componentDials[group.Key] = (text, dial, gauge, name, value);
            content = readout;
        }
        var button = new Button
        {
            Width = width,
            Height = height,
            Tag = group.Key,
            Content = content,
            Background = Ink("#0A140E"),
            BorderBrush = accent,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(0),
            ClipToBounds = true,
            ToolTip = string.Join(Environment.NewLine, group.Devices.Select(device => device.Name)) +
                Environment.NewLine + WindowsStatus(group)
        };
        AutomationProperties.SetName(button, group.Title);
        button.Click += (_, _) => Select(group);
        Place(button, x, y);
        Panel.SetZIndex(button, 8);
    }

    private void DrawDriveCard(BoardDevice device, int index, double top)
    {
        var slot = DriveSlot(index);
        var group = Find("storage") with { Devices = [device] };
        var button = new Button
        {
            Width = slot.Width,
            Height = slot.Height,
            Tag = "drive:" + device.Id,
            Background = Ink("#0A140E"),
            BorderBrush = Ink(group.Accent),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 4, 4, 4),
            Content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = $"{index + 1:00}  {device.Name}", Foreground = Ink("#C6D5C9"),
                        FontSize = 9, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = WindowsStatus(group), Foreground = Ink("#8DA293"),
                        FontFamily = new FontFamily("Consolas"), FontSize = 8 }
                }
            },
            ToolTip = device.Name + Environment.NewLine + device.Id + Environment.NewLine + WindowsStatus(group)
        };
        button.Click += (_, _) => Select(group);
        Place(button, slot.X, top + slot.Y);
        Panel.SetZIndex(button, 5);
    }

    private void DrawPeripheralCard(BoardGroup family, BoardDevice device, int index, double top)
    {
        var group = family with { Devices = [device] };
        var button = new Button
        {
            Width = 298,
            Height = 64,
            Tag = "device:" + device.Id,
            Background = Ink("#0A140E"),
            BorderBrush = Ink(family.Accent),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 4, 4, 4),
            Content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = $"{index + 1:00}  {device.Name}", Foreground = Ink("#C6D5C9"),
                        FontSize = 9, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = $"{family.Title}  /  {WindowsStatus(group)}",
                        Foreground = Ink("#8DA293"), FontFamily = new FontFamily("Consolas"), FontSize = 8 }
                }
            },
            ToolTip = device.Name + Environment.NewLine + device.Id + Environment.NewLine + device.Usage
        };
        button.Click += (_, _) => Select(group);
        Place(button, 58 + index % 4 * 310, top + index / 4 * 68);
        Panel.SetZIndex(button, 5);
    }

    private Polyline AddPolyline(IEnumerable<Point> points, Brush stroke, double thickness, string tag)
    {
        var line = new Polyline
        {
            Points = new PointCollection(points),
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false,
            Tag = tag
        };
        BoardCanvas.Children.Add(line);
        Panel.SetZIndex(line, -1);
        return line;
    }

    private Rectangle AddRect(double x, double y, double width, double height, Brush fill, Brush stroke, string tag)
    {
        var rectangle = new Rectangle
        {
            Width = width,
            Height = height,
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = .8,
            IsHitTestVisible = false,
            Tag = tag
        };
        Place(rectangle, x, y);
        return rectangle;
    }

    private Ellipse AddEllipse(double x, double y, double width, double height, Brush fill, Brush stroke, string tag)
    {
        var ellipse = new Ellipse
        {
            Width = width,
            Height = height,
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = .8,
            IsHitTestVisible = false,
            Tag = tag
        };
        Place(ellipse, x, y);
        return ellipse;
    }

    private void AddText(string text, double x, double y, Brush color, double size, double width,
        FontWeight? weight = null)
    {
        var label = new TextBlock
        {
            Text = text,
            Width = width,
            Foreground = color,
            FontFamily = new FontFamily("Consolas"),
            FontSize = size,
            FontWeight = weight ?? FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsHitTestVisible = false
        };
        Place(label, x, y);
        Panel.SetZIndex(label, 6);
    }

}
