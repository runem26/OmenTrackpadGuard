using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace OmenTrackpadGuard;

internal sealed class GuardTrayContext : ApplicationContext
{
    private const int HotkeyId = 0x0751;

    private readonly TouchpadHardwareEngine _engine;
    private readonly LocalWebServer _webServer;
    private readonly PermanentInputSinkForm _sinkForm;
    private readonly GuardControlWindow _controlWindow;
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _autoToggleItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly Icon _armedIcon;
    private readonly Icon _pausedIcon;
    private readonly SynchronizationContext _uiContext;

    public GuardTrayContext(bool openWindowOnLaunch)
    {
        _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        GuardConfig cfg = ConfigStore.Load();
        _engine = new TouchpadHardwareEngine(cfg);

        _armedIcon = CreateBadgeIcon(Color.FromArgb(16, 185, 129));
        _pausedIcon = CreateBadgeIcon(Color.FromArgb(148, 163, 184));

        // 1. Permanent invisible Winsta0\Default sink window (never recreated, never shown in main taskbar)
        _sinkForm = new PermanentInputSinkForm(_engine);
        IntPtr sinkHwnd = _sinkForm.Handle;
        _engine.AttachSinkWindow(sinkHwnd, _uiContext);
        RegisterConfiguredHotkey(cfg.PanicHotkey);

        // 2. Control window (only appears when user opens it; clicking X or Minimize hides it from main taskbar!)
        _controlWindow = new GuardControlWindow(
            _engine,
            _armedIcon,
            _pausedIcon,
            onOpenWeb: OpenDashboard,
            onQuitApp: ExitThread);

        _webServer = new LocalWebServer(_engine, cfg.WebPort, hk =>
        {
            _uiContext.Post(_ => RegisterConfiguredHotkey(hk), null);
        });
        _webServer.Start();

        // 3. Right-side System Tray Icon & Context Menu
        var menu = new ContextMenuStrip();
        var openWindowItem = new ToolStripMenuItem("Open Trackpad Guard", null, (_, _) => ShowControlWindow())
        {
            Font = new Font(SystemFonts.MenuFont ?? SystemFonts.DefaultFont, FontStyle.Bold)
        };
        var openWebItem = new ToolStripMenuItem("Open Web Monitor", null, (_, _) => OpenDashboard());
        var resetNowItem = new ToolStripMenuItem("Reset Touchpad Now (F9)", null, async (_, _) =>
        {
            await _engine.ExecuteResetAsync("Manual: Tray Menu", isAuto: false);
        });

        _autoToggleItem = new ToolStripMenuItem("Auto-Recalibrate on Finger Lift")
        {
            Checked = cfg.AutoResetEnabled,
            CheckOnClick = true
        };
        _autoToggleItem.Click += (_, _) =>
        {
            GuardConfig current = _engine.GetConfig();
            current.AutoResetEnabled = _autoToggleItem.Checked;
            _engine.UpdateConfig(current);
        };

        _startupItem = new ToolStripMenuItem("Start Automatically with Windows")
        {
            Checked = cfg.StartWithWindows,
            CheckOnClick = true
        };
        _startupItem.Click += (_, _) =>
        {
            GuardConfig current = _engine.GetConfig();
            current.StartWithWindows = _startupItem.Checked;
            _engine.UpdateConfig(current);
        };

        var exitItem = new ToolStripMenuItem("Quit OMEN Trackpad Guard", null, (_, _) => ExitThread());

        menu.Items.Add(openWindowItem);
        menu.Items.Add(openWebItem);
        menu.Items.Add(resetNowItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_autoToggleItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new NotifyIcon
        {
            Icon = cfg.AutoResetEnabled ? _armedIcon : _pausedIcon,
            Text = "OMEN 16 Trackpad Guard — Armed",
            ContextMenuStrip = menu,
            Visible = true
        };
        // Single left-click or double-click on the right-side tray icon toggles/opens the window
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ShowControlWindow();
            }
        };

        _engine.StateChanged += () =>
        {
            _uiContext.Post(_ => RefreshTrayAndWindow(), null);
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) => _engine.EnsureHardwareRestoredSynchronously();

        RefreshTrayAndWindow();

        if (openWindowOnLaunch)
        {
            ShowControlWindow();
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(1200);
            TouchpadHardwareEngine.TrimMemoryFootprint();
        });
    }

    public void ShowControlWindow()
    {
        if (!_controlWindow.Visible)
        {
            _controlWindow.Show();
        }
        if (_controlWindow.WindowState == FormWindowState.Minimized)
        {
            _controlWindow.WindowState = FormWindowState.Normal;
        }
        _controlWindow.Activate();
    }

    private void RefreshTrayAndWindow()
    {
        GuardConfig cfg = _engine.GetConfig();
        var summary = _engine.GetQuickSummary();

        _autoToggleItem.Checked = cfg.AutoResetEnabled;
        _startupItem.Checked = cfg.StartWithWindows;
        _trayIcon.Icon = cfg.AutoResetEnabled ? _armedIcon : _pausedIcon;
        _trayIcon.Text = cfg.AutoResetEnabled
            ? $"OMEN Trackpad Guard — Armed ({summary.Resets} resets)"
            : "OMEN Trackpad Guard — Paused";

        _controlWindow.RefreshFromEngine();
    }

    private void OpenDashboard()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_webServer.BaseUrl) { UseShellExecute = true });
        }
        catch { }
    }

    private void RegisterConfiguredHotkey(string hotkeySpec)
    {
        NativeMethods.UnregisterHotKey(_sinkForm.Handle, HotkeyId);
        if (string.IsNullOrWhiteSpace(hotkeySpec) || hotkeySpec.Equals("None", StringComparison.OrdinalIgnoreCase))
            return;

        uint mods = NativeMethods.MOD_NOREPEAT;
        uint vk = 0;

        string[] parts = hotkeySpec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase)) mods |= NativeMethods.MOD_ALT;
            else if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)) mods |= NativeMethods.MOD_CONTROL;
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase)) mods |= NativeMethods.MOD_SHIFT;
            else if (part.Equals("F8", StringComparison.OrdinalIgnoreCase)) vk = 0x77;
            else if (part.Equals("F9", StringComparison.OrdinalIgnoreCase)) vk = 0x78;
            else if (part.Equals("F10", StringComparison.OrdinalIgnoreCase)) vk = 0x79;
            else if (part.Equals("F11", StringComparison.OrdinalIgnoreCase)) vk = 0x7A;
        }

        if (vk != 0)
        {
            NativeMethods.RegisterHotKey(_sinkForm.Handle, HotkeyId, mods, vk);
        }
    }

    protected override void ExitThreadCore()
    {
        NativeMethods.UnregisterHotKey(_sinkForm.Handle, HotkeyId);
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _controlWindow.ForceDispose();
        _webServer.Dispose();
        _sinkForm.Dispose();
        _engine.Dispose();
        base.ExitThreadCore();
    }

    private static Icon CreateBadgeIcon(Color accent)
    {
        using var bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(20, 25, 35));
            using var borderPen = new Pen(accent, 2.5f);
            g.FillRectangle(bgBrush, 3, 5, 26, 22);
            g.DrawRectangle(borderPen, 3, 5, 26, 22);

            using var linePen = new Pen(Color.FromArgb(95, 255, 255, 255), 1.5f);
            g.DrawLine(linePen, 5, 20, 27, 20);
            g.DrawLine(linePen, 16, 20, 16, 26);

            using var dotBrush = new SolidBrush(accent);
            g.FillEllipse(dotBrush, 12, 9, 8, 8);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    private sealed class PermanentInputSinkForm : Form
    {
        private readonly TouchpadHardwareEngine _engine;

        public PermanentInputSinkForm(TouchpadHardwareEngine engine)
        {
            _engine = engine;
            Text = "OmenTrackpadGuardRawInputSink";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
            Opacity = 0;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                const int WS_EX_TOOLWINDOW = 0x00000080;
                const int WS_EX_NOACTIVATE = 0x08000000;
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_INPUT)
            {
                _engine.ProcessWmInput(m.LParam);
            }
            else if (m.Msg == NativeMethods.WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
            {
                string hk = _engine.GetConfig().PanicHotkey;
                _ = _engine.ExecuteResetAsync($"Hotkey ({hk})", isAuto: false);
            }
            else if (m.Msg == NativeMethods.WM_POWERBROADCAST)
            {
                int evt = m.WParam.ToInt32();
                if (evt == NativeMethods.PBT_APMSUSPEND)
                {
                    _engine.OnPowerSuspend();
                }
                else if (evt == NativeMethods.PBT_APMRESUMESUSPEND || evt == NativeMethods.PBT_APMRESUMEAUTOMATIC)
                {
                    _engine.OnPowerResume();
                }
            }
            else if (m.Msg == NativeMethods.WM_DEVICECHANGE && m.WParam.ToInt32() == NativeMethods.DBT_DEVNODES_CHANGED)
            {
                _engine.OnDeviceChange();
            }

            base.WndProc(ref m);
        }
    }
}

internal sealed class GuardControlWindow : Form
{
    private readonly TouchpadHardwareEngine _engine;
    private readonly Icon _armedIcon;
    private readonly Icon _pausedIcon;
    private readonly Label _statusLabel;
    private readonly Label _statsLabel;
    private readonly CheckBox _chkAuto;
    private readonly CheckBox _chkStartup;
    private readonly ComboBox _cmbMode;
    private readonly NumericUpDown _numLiftMs;

    private bool _forceClose;
    private bool _suppressUiEvents;

    public GuardControlWindow(
        TouchpadHardwareEngine engine,
        Icon armedIcon,
        Icon pausedIcon,
        Action onOpenWeb,
        Action onQuitApp)
    {
        _engine = engine;
        _armedIcon = armedIcon;
        _pausedIcon = pausedIcon;

        GuardConfig cfg = _engine.GetConfig();

        Text = "OMEN Trackpad Guard";
        Icon = cfg.AutoResetEnabled ? _armedIcon : _pausedIcon;
        ShowInTaskbar = true;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = true;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(380, 275);
        BackColor = Color.FromArgb(18, 22, 30);
        ForeColor = Color.FromArgb(240, 246, 252);
        Font = new Font("Segoe UI", 9.25f, FontStyle.Regular);

        var titleLbl = new Label
        {
            Text = "OMEN 16 Trackpad Guard",
            Font = new Font("Segoe UI", 11.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(240, 246, 252),
            Location = new Point(16, 14),
            AutoSize = true
        };

        _statusLabel = new Label
        {
            Text = "● Armed — 0.0% Idle CPU",
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            ForeColor = Color.FromArgb(74, 222, 128),
            Location = new Point(16, 40),
            Size = new Size(348, 20)
        };

        _statsLabel = new Label
        {
            Text = "Resets: 0  ·  Last: Never",
            ForeColor = Color.FromArgb(148, 163, 184),
            Location = new Point(16, 62),
            Size = new Size(348, 20)
        };

        _chkAuto = new CheckBox
        {
            Text = "Auto-Reset Trackpad on Finger Lift",
            Checked = cfg.AutoResetEnabled,
            Location = new Point(18, 92),
            Size = new Size(340, 24),
            ForeColor = Color.FromArgb(240, 246, 252)
        };
        _chkAuto.CheckedChanged += OnControlChanged;

        _chkStartup = new CheckBox
        {
            Text = "Run Automatically on Every Windows Startup",
            Checked = cfg.StartWithWindows,
            Location = new Point(18, 118),
            Size = new Size(340, 24),
            ForeColor = Color.FromArgb(240, 246, 252)
        };
        _chkStartup.CheckedChanged += OnControlChanged;

        var modeLbl = new Label
        {
            Text = "Mode:",
            Location = new Point(16, 153),
            AutoSize = true,
            ForeColor = Color.FromArgb(148, 163, 184)
        };

        _cmbMode = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(68, 150),
            Size = new Size(172, 25),
            BackColor = Color.FromArgb(30, 38, 50),
            ForeColor = Color.FromArgb(240, 246, 252),
            FlatStyle = FlatStyle.Flat
        };
        _cmbMode.Items.AddRange(new object[]
        {
            "Fn+F11 + I2C (Strongest)",
            "Silent I2C Only (No Icon)",
            "Surface Switch Fast"
        });
        _cmbMode.SelectedIndex = ModeToIndex(cfg.Mode);
        _cmbMode.SelectedIndexChanged += OnControlChanged;

        var liftLbl = new Label
        {
            Text = "Lift ms:",
            Location = new Point(250, 153),
            AutoSize = true,
            ForeColor = Color.FromArgb(148, 163, 184)
        };

        _numLiftMs = new NumericUpDown
        {
            Minimum = 80,
            Maximum = 1500,
            Increment = 10,
            Value = Math.Clamp(cfg.FingerLiftDelayMs, 80, 1500),
            Location = new Point(302, 150),
            Size = new Size(62, 25),
            BackColor = Color.FromArgb(30, 38, 50),
            ForeColor = Color.FromArgb(240, 246, 252)
        };
        _numLiftMs.ValueChanged += OnControlChanged;

        var btnReset = CreateStyledButton("Reset Now (F9)", new Point(16, 192), new Size(124, 34), Color.FromArgb(2, 132, 199));
        btnReset.Click += async (_, _) =>
        {
            await _engine.ExecuteResetAsync("Manual: Control Window", isAuto: false);
        };

        var btnWeb = CreateStyledButton("Web Monitor", new Point(148, 192), new Size(116, 34), Color.FromArgb(38, 46, 60));
        btnWeb.Click += (_, _) => onOpenWeb();

        var btnQuit = CreateStyledButton("Quit App", new Point(272, 192), new Size(92, 34), Color.FromArgb(62, 32, 38));
        btnQuit.Click += (_, _) => onQuitApp();

        var hintLbl = new Label
        {
            Text = "Closing (X) or minimizing hides this window to your right-side tray icon.",
            Font = new Font("Segoe UI", 8f, FontStyle.Regular),
            ForeColor = Color.FromArgb(120, 135, 155),
            Location = new Point(16, 240),
            Size = new Size(352, 20)
        };

        Controls.AddRange(new Control[]
        {
            titleLbl, _statusLabel, _statsLabel,
            _chkAuto, _chkStartup,
            modeLbl, _cmbMode, liftLbl, _numLiftMs,
            btnReset, btnWeb, btnQuit, hintLbl
        });

        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized)
            {
                HideToTray();
            }
        };
    }

    private void HideToTray()
    {
        Hide();
        TouchpadHardwareEngine.TrimMemoryFootprint();
    }

    public void ForceDispose()
    {
        _forceClose = true;
        Close();
        Dispose();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_forceClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        base.OnFormClosing(e);
    }

    private static Button CreateStyledButton(string text, Point loc, Size size, Color bg)
    {
        var btn = new Button
        {
            Text = text,
            Location = loc,
            Size = size,
            FlatStyle = FlatStyle.Flat,
            BackColor = bg,
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
            Font = new Font("Segoe UI", 8.75f, FontStyle.Bold)
        };
        btn.FlatAppearance.BorderColor = Color.FromArgb(65, 78, 98);
        btn.FlatAppearance.BorderSize = 1;
        return btn;
    }

    private static int ModeToIndex(ResetMode mode) => mode switch
    {
        ResetMode.CombinedOsAndI2c => 0,
        ResetMode.HybridI2cReset => 1,
        ResetMode.SurfaceSwitchOnly => 2,
        _ => 0
    };

    private static ResetMode IndexToMode(int idx) => idx switch
    {
        0 => ResetMode.CombinedOsAndI2c,
        1 => ResetMode.HybridI2cReset,
        2 => ResetMode.SurfaceSwitchOnly,
        _ => ResetMode.CombinedOsAndI2c
    };

    private void OnControlChanged(object? sender, EventArgs e)
    {
        if (_suppressUiEvents) return;
        GuardConfig current = _engine.GetConfig();
        current.AutoResetEnabled = _chkAuto.Checked;
        current.StartWithWindows = _chkStartup.Checked;
        current.Mode = IndexToMode(_cmbMode.SelectedIndex);
        current.FingerLiftDelayMs = (int)_numLiftMs.Value;
        _engine.UpdateConfig(current);
    }

    public void RefreshFromEngine()
    {
        _suppressUiEvents = true;
        try
        {
            GuardConfig cfg = _engine.GetConfig();
            var summary = _engine.GetQuickSummary();

            _chkAuto.Checked = cfg.AutoResetEnabled;
            _chkStartup.Checked = cfg.StartWithWindows;
            _cmbMode.SelectedIndex = ModeToIndex(cfg.Mode);
            _numLiftMs.Value = Math.Clamp(cfg.FingerLiftDelayMs, 80, 1500);

            Icon = cfg.AutoResetEnabled ? _armedIcon : _pausedIcon;
            Text = cfg.AutoResetEnabled
                ? $"OMEN Trackpad Guard [Armed · {summary.Resets}]"
                : "OMEN Trackpad Guard [Paused]";

            _statusLabel.Text = cfg.AutoResetEnabled
                ? $"● Armed — 0.0% Idle CPU ({cfg.FingerLiftDelayMs}ms lift)"
                : "○ Auto-Reset Paused";
            _statusLabel.ForeColor = cfg.AutoResetEnabled
                ? Color.FromArgb(74, 222, 128)
                : Color.FromArgb(148, 163, 184);

            _statsLabel.Text = $"Resets Executed: {summary.Resets}   ·   Last: {summary.LastTime}";
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }
}

internal static class Program
{
    private const string ShowWindowEventName = @"Local\OmenTrackpadGuard_ShowWindowEvent";

    [STAThread]
    private static void Main(string[] args)
    {
        WindowsFormsSynchronizationContext.AutoInstall = true;
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        using var mutex = new Mutex(true, @"Local\OmenTrackpadGuard_ELAN0751_Singleton", out bool isNewInstance);

        bool startHiddenInTray = args.Any(a =>
            a.Equals("--startup", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--background", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--headless", StringComparison.OrdinalIgnoreCase));

        if (!isNewInstance)
        {
            if (!startHiddenInTray)
            {
                showEvent.Set();
            }
            return;
        }

        ApplicationConfiguration.Initialize();
        var uiSync = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(uiSync);

        var ctx = new GuardTrayContext(openWindowOnLaunch: !startHiddenInTray);

        // Listen for second-instance launches so running the shortcut pops up the control window
        _ = Task.Run(() =>
        {
            while (showEvent.WaitOne())
            {
                uiSync.Post(_ => ctx.ShowControlWindow(), null);
            }
        });

        Application.Run(ctx);
    }
}
