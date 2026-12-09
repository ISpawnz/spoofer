namespace SpooferGui;

internal sealed class MainForm : Form
{
    private const string ServiceName = "spoofer";
    private const int DriveScanCount = 16;

    private const int ColStatus = 6;

    private static readonly Color Ink = Color.FromArgb(17, 24, 39);
    private static readonly Color Muted = Color.FromArgb(107, 114, 128);
    private static readonly Color Border = Color.FromArgb(208, 213, 221);
    private static readonly Color Accent = Color.FromArgb(37, 99, 235);
    private static readonly Color Surface = Color.White;
    private static readonly Color Canvas = Color.FromArgb(247, 248, 250);

    private readonly Label _badge = new();
    private readonly Label _pathLabel = new();
    private readonly DataGridView _grid = new();
    private readonly TextBox _log = new();
    private readonly Button _refresh = new();
    private readonly Button _reload = new();
    private readonly Button _install = new();
    private readonly Button _stop = new();
    private readonly Button _remove = new();

    private string? _driverPath;
    private TableLayoutPanel? _root;

    public MainForm()
    {
        BuildUi();

        _driverPath = FindDriver();
        UpdatePathLabel();
        RefreshState();
        RefreshDisks();

        if (!IsAdministrator())
            Log("AVISO: sem elevação os IOCTLs vão falhar com acesso negado.");

        Log("WMI (Win32_DiskDrive) lê pelo mesmo caminho do StorageProperty, então mostra o mesmo valor.");
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        var scale = DeviceDpi / 96f;
        if (Math.Abs(scale - 1f) < 0.05f)
            return;

        var working = Screen.FromControl(this).WorkingArea;

        MinimumSize = Fit(new Size(980, 620), scale, working);
        Size = Fit(new Size(1120, 700), scale, working);
        Padding = new Padding(
            (int)Math.Round(18 * scale),
            (int)Math.Round(14 * scale),
            (int)Math.Round(18 * scale),
            (int)Math.Round(14 * scale));

        _grid.RowTemplate.Height = (int)Math.Round(28 * scale);
        _grid.ColumnHeadersHeight = (int)Math.Round(32 * scale);

        if (_root is not null)
            _root.RowStyles[3].Height = (int)Math.Round(152 * scale);

        CenterToScreen();
    }

    private static Size Fit(Size design, float scale, Rectangle working)
    {
        var width = Math.Min((int)Math.Round(design.Width * scale), working.Width - 24);
        var height = Math.Min((int)Math.Round(design.Height * scale), working.Height - 24);
        return new Size(Math.Max(560, width), Math.Max(360, height));
    }

    private void BuildUi()
    {
        Text = "Storage Serial Spoofer";
        StartPosition = FormStartPosition.CenterScreen;

        // Sizes are designed at 96 DPI and scaled once, in OnLoad, from the
        // monitor DPI. WinForms' own auto-scaling is left off: it rescales the
        // form from the DPI captured at construction, which produces a window
        // that is too small for its own fonts on mixed-DPI machines.
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Segoe UI", 9F);
        BackColor = Canvas;
        Padding = new Padding(18, 14, 18, 14);
        MinimumSize = new Size(980, 620);
        Size = new Size(1120, 700);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Canvas
        };
        _root = root;
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 152));

        root.Controls.Add(BuildHeader(), 0, 0);
        root.Controls.Add(BuildToolbar(), 0, 1);
        root.Controls.Add(BuildGrid(), 0, 2);
        root.Controls.Add(BuildLog(), 0, 3);
        Controls.Add(root);
    }

    private Control BuildHeader()
    {
        var panel = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 3,
            Dock = DockStyle.Fill,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 10)
        };
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var title = new Label
        {
            Text = "Storage Serial Spoofer",
            Font = new Font("Segoe UI Semibold", 17F),
            ForeColor = Ink,
            AutoSize = true,
            Margin = new Padding(0)
        };

        var subtitle = new Label
        {
            Text = "Serial falso por boot · driver WDM x64 interceptando \\Driver\\Disk",
            Font = new Font("Segoe UI", 9F),
            ForeColor = Muted,
            AutoSize = true,
            Margin = new Padding(0, 2, 0, 8)
        };

        var statusRow = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 1,
            Dock = DockStyle.Fill,
            AutoSize = true,
            Margin = new Padding(0)
        };
        statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _badge.AutoSize = true;
        _badge.MinimumSize = new Size(122, 26);
        _badge.Padding = new Padding(12, 4, 12, 4);
        _badge.TextAlign = ContentAlignment.MiddleCenter;
        _badge.Font = new Font("Segoe UI Semibold", 9F);
        _badge.ForeColor = Color.White;
        _badge.Margin = new Padding(0, 0, 10, 0);

        _pathLabel.AutoSize = false;
        _pathLabel.AutoEllipsis = true;
        _pathLabel.Dock = DockStyle.Fill;
        _pathLabel.TextAlign = ContentAlignment.MiddleLeft;
        _pathLabel.ForeColor = Muted;
        _pathLabel.Font = new Font("Consolas", 8.5F);

        statusRow.Controls.Add(_badge, 0, 0);
        statusRow.Controls.Add(_pathLabel, 1, 0);
        statusRow.Controls.Add(MakeButton("Procurar...", false, OnBrowse), 2, 0);

        panel.Controls.Add(title, 0, 0);
        panel.Controls.Add(subtitle, 0, 1);
        panel.Controls.Add(statusRow, 0, 2);
        return panel;
    }

    private Control BuildToolbar()
    {
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 10)
        };

        flow.Controls.AddRange(new Control[]
        {
            MakeButton("Atualizar", true, OnRefresh),
            MakeButton("Novo serial (reiniciar driver)", false, OnReload),
            MakeButton("Instalar / iniciar", false, OnInstall),
            MakeButton("Parar", false, OnStop),
            MakeButton("Remover", false, OnRemove)
        });

        return flow;
    }

    private Button MakeButton(string text, bool primary, EventHandler onClick)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(12, 6, 12, 6),
            Margin = new Padding(0, 0, 8, 0),
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Accent : Surface,
            ForeColor = primary ? Color.White : Ink,
            Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderColor = primary ? Accent : Border;
        button.FlatAppearance.BorderSize = 1;
        button.Click += onClick;
        return button;
    }

    private Control BuildGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.BackgroundColor = Surface;
        _grid.BorderStyle = BorderStyle.FixedSingle;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.ReadOnly = true;
        _grid.RowHeadersVisible = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.ColumnHeadersHeight = 32;
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _grid.EnableHeadersVisualStyles = false;
        _grid.GridColor = Color.FromArgb(229, 231, 235);
        _grid.RowTemplate.Height = 28;
        _grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;

        _grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(243, 244, 246);
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = Ink;
        _grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI Semibold", 9F);
        _grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(6, 0, 6, 0);
        _grid.DefaultCellStyle.Padding = new Padding(6, 0, 6, 0);
        _grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(219, 234, 254);
        _grid.DefaultCellStyle.SelectionForeColor = Ink;
        _grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(250, 250, 252);

        AddColumn("drive", "Disco", 7);
        AddColumn("model", "Modelo", 30);
        AddColumn("size", "Tamanho", 11, right: true);
        AddColumn("query", "StorageProperty", 18, mono: true);
        AddColumn("smart", "SMART", 15, mono: true);
        AddColumn("ata", "ATA pass-through", 15, mono: true);
        AddColumn("status", "Situação", 13);

        var menu = new ContextMenuStrip();
        var copy = new ToolStripMenuItem("Copiar valor");
        copy.Click += (_, _) =>
        {
            if (_grid.CurrentCell?.Value is string text && !string.IsNullOrEmpty(text))
                Clipboard.SetText(text);
        };
        menu.Items.Add(copy);
        _grid.ContextMenuStrip = menu;

        return _grid;
    }

    private void AddColumn(string name, string header, float weight, bool mono = false, bool right = false)
    {
        var column = new DataGridViewTextBoxColumn
        {
            Name = name,
            HeaderText = header,
            FillWeight = weight,
            ReadOnly = true,
            SortMode = DataGridViewColumnSortMode.NotSortable
        };

        if (mono)
            column.DefaultCellStyle.Font = new Font("Consolas", 9F);

        if (right)
            column.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;

        _grid.Columns.Add(column);
    }

    private Control BuildLog()
    {
        var group = new GroupBox
        {
            Text = "Registro",
            Dock = DockStyle.Fill,
            ForeColor = Muted,
            Padding = new Padding(10)
        };

        _log.Dock = DockStyle.Fill;
        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.Vertical;
        _log.BorderStyle = BorderStyle.None;
        _log.BackColor = Surface;
        _log.ForeColor = Ink;
        _log.Font = new Font("Consolas", 8.75F);

        group.Controls.Add(_log);
        return group;
    }

    private void RefreshState()
    {
        DriverState state;
        try
        {
            state = DriverService.GetState(ServiceName);
        }
        catch (Exception ex)
        {
            state = DriverState.Unknown;
            Log("Estado do serviço: " + ex.Message);
        }

        var (text, color) = state switch
        {
            DriverState.Running => ("Em execução", Color.FromArgb(22, 163, 74)),
            DriverState.Stopped => ("Parado", Color.FromArgb(217, 119, 6)),
            DriverState.Pending => ("Transição", Color.FromArgb(217, 119, 6)),
            DriverState.NotInstalled => ("Não instalado", Color.FromArgb(107, 114, 128)),
            _ => ("Desconhecido", Color.FromArgb(220, 38, 38))
        };

        _badge.Text = text;
        _badge.BackColor = color;

        _install.Enabled = _driverPath is not null && state != DriverState.Running;
        _stop.Enabled = state == DriverState.Running;
        _reload.Enabled = state == DriverState.Running;
        _remove.Enabled = state is DriverState.Running or DriverState.Stopped or DriverState.Pending;
    }

    private void RefreshDisks()
    {
        try
        {
            var disks = DeviceProbe.ReadAll(DriveScanCount);
            _grid.Rows.Clear();

            foreach (var disk in disks)
            {
                var (status, color) = DescribeStatus(disk);
                var row = _grid.Rows.Add(
                    disk.Index.ToString(),
                    string.IsNullOrWhiteSpace(disk.Model) ? "—" : disk.Model,
                    FormatSize(disk.SizeBytes),
                    Show(disk.QuerySerial, disk.QueryError),
                    Show(disk.SmartSerial, disk.SmartError),
                    Show(disk.AtaSerial, disk.AtaError),
                    status);

                _grid.Rows[row].Cells[ColStatus].Style.ForeColor = color;
                _grid.Rows[row].Cells[ColStatus].Style.Font = new Font("Segoe UI Semibold", 9F);
            }

            Log(disks.Count == 0
                ? "Nenhum disco físico encontrado."
                : $"{disks.Count} disco(s) lido(s).");
        }
        catch (Exception ex)
        {
            Log("Falha ao ler os discos: " + ex.Message);
        }
    }

    private static (string Text, Color Color) DescribeStatus(DiskSnapshot disk)
    {
        var values = new List<string>();
        if (!string.IsNullOrWhiteSpace(disk.QuerySerial)) values.Add(disk.QuerySerial!);
        if (!string.IsNullOrWhiteSpace(disk.SmartSerial)) values.Add(disk.SmartSerial!);
        if (!string.IsNullOrWhiteSpace(disk.AtaSerial)) values.Add(disk.AtaSerial!);

        if (values.Count == 0)
            return ("sem leitura", Color.FromArgb(107, 114, 128));
        if (values.Count == 1)
            return ("parcial", Color.FromArgb(217, 119, 6));
        if (values.Distinct(StringComparer.Ordinal).Count() == 1)
            return ("consistente", Color.FromArgb(22, 163, 74));

        return ("divergente", Color.FromArgb(220, 38, 38));
    }

    private static string Show(string? serial, string? error)
    {
        if (!string.IsNullOrWhiteSpace(serial))
            return serial!.Trim();
        if (!string.IsNullOrWhiteSpace(error))
            return "<" + error + ">";
        return "—";
    }

    private static string FormatSize(ulong bytes)
    {
        if (bytes == 0)
            return "—";

        return (bytes / (1024.0 * 1024 * 1024)).ToString("N1") + " GB";
    }

    private void OnRefresh(object? sender, EventArgs e)
    {
        RefreshState();
        RefreshDisks();
    }

    private void OnInstall(object? sender, EventArgs e)
    {
        if (_driverPath is null || !File.Exists(_driverPath))
        {
            MessageBox.Show(this,
                "spoofer.sys não encontrado. Rode build.ps1 ou selecione o arquivo em \"Procurar...\".",
                "Instalar driver",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        Run("Instalar driver", () =>
        {
            DriverService.Remove(ServiceName);
            DriverService.Install(ServiceName, _driverPath);
            DriverService.Start(ServiceName);
            DriverService.WaitForState(ServiceName, DriverState.Running, 5000);
        });
    }

    private void OnReload(object? sender, EventArgs e)
    {
        Run("Recarregar driver (novo serial)", () =>
        {
            DriverService.Stop(ServiceName);
            DriverService.WaitForState(ServiceName, DriverState.Stopped, 5000);
            DriverService.Start(ServiceName);
            DriverService.WaitForState(ServiceName, DriverState.Running, 5000);
        });
    }

    private void OnStop(object? sender, EventArgs e)
    {
        Run("Parar driver", () =>
        {
            DriverService.Stop(ServiceName);
            DriverService.WaitForState(ServiceName, DriverState.Stopped, 5000);
        });
    }

    private void OnRemove(object? sender, EventArgs e)
    {
        Run("Remover driver", () => DriverService.Remove(ServiceName));
    }

    private void OnBrowse(object? sender, EventArgs e)
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Selecione spoofer.sys",
            Filter = "Driver (*.sys)|*.sys|Todos os arquivos (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        _driverPath = dialog.FileName;
        UpdatePathLabel();
        RefreshState();
        Log("Driver selecionado: " + _driverPath);
    }

    private void Run(string description, Action action)
    {
        try
        {
            UseWaitCursor = true;
            action();
            Log(description + ": ok");
        }
        catch (Exception ex)
        {
            Log($"{description}: {ex.Message}");
            MessageBox.Show(this, ex.Message, description, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            UseWaitCursor = false;
            RefreshState();
            RefreshDisks();
        }
    }

    private void UpdatePathLabel()
    {
        _pathLabel.Text = _driverPath ?? "spoofer.sys não encontrado — rode .\\build.ps1";
    }

    private void Log(string message)
    {
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }

    private static string? FindDriver()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "spoofer.sys");
        if (File.Exists(local))
            return local;

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 6 && directory is not null; depth++, directory = directory.Parent)
        {
            foreach (var configuration in new[] { "Release", "Debug" })
            {
                var candidate = Path.Combine(directory.FullName, "build", "x64", configuration, "spoofer.sys");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static bool IsAdministrator()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }
}
