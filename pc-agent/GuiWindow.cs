using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PcAgent;

public static class TrayGuiHost
{
    public const string ShowGuiEventName = @"Local\PcRemoteShowGui";

    public static void Run(
        AgentConfig config,
        string configPath,
        bool startWindowVisible,
        Func<bool> isStartupEnabled,
        Action<bool> setStartupEnabled)
    {
        var thread = new Thread(() =>
        {
            var app = new System.Windows.Application
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown
            };

            var client = new RelayClient(config, configPath);
            var agentCts = new CancellationTokenSource();
            var agentTask = Task.Run(() => client.RunAsync(agentCts.Token));

            ControlWindow? window = null;
            void ShowOrActivateWindow()
            {
                app.Dispatcher.Invoke(() =>
                {
                    if (window is null)
                    {
                        window = new ControlWindow(
                            config,
                            configPath,
                            client,
                            isStartupEnabled,
                            setStartupEnabled,
                            onRestartAgent: () =>
                            {
                                agentCts.Cancel();
                                agentCts = new CancellationTokenSource();
                                agentTask = Task.Run(() => client.RunAsync(agentCts.Token));
                            },
                            onExitApp: () =>
                            {
                                agentCts.Cancel();
                                app.Shutdown();
                            });
                    }
                    window.RefreshUi();
                    window.Show();
                    if (window.WindowState == WindowState.Minimized)
                        window.WindowState = WindowState.Normal;
                    window.Activate();
                });
            }

            client.ApprovalHandler = (phoneName, phoneId) =>
            {
                var tcs = new TaskCompletionSource<bool>();
                app.Dispatcher.Invoke(() =>
                {
                    var res = System.Windows.MessageBox.Show(
                        $"Allow '{phoneName}' ({phoneId}) to control this PC?",
                        "Backdoor — Pair Request",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    tcs.SetResult(res == MessageBoxResult.Yes);
                });
                return tcs.Task;
            };

            using var trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Text = $"Backdoor ({config.DeviceName})",
                Icon = System.Drawing.SystemIcons.Application,
                Visible = true
            };

            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("Open Backdoor Control", null, (_, _) => ShowOrActivateWindow());
            menu.Items.Add("Disconnect All Phones", null, (_, _) => _ = Task.Run(() => client.DisconnectAllAsync()));
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("Quit", null, (_, _) =>
            {
                agentCts.Cancel();
                trayIcon.Visible = false;
                app.Dispatcher.Invoke(() => app.Shutdown());
            });
            trayIcon.ContextMenuStrip = menu;
            trayIcon.DoubleClick += (_, _) => ShowOrActivateWindow();

            using var showGuiEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowGuiEventName);
            using var signalCts = new CancellationTokenSource();
            _ = Task.Run(() =>
            {
                while (!signalCts.IsCancellationRequested)
                {
                    if (showGuiEvent.WaitOne(300))
                    {
                        ShowOrActivateWindow();
                    }
                }
            });

            if (startWindowVisible)
            {
                ShowOrActivateWindow();
            }

            app.Run();
            signalCts.Cancel();
            agentCts.Cancel();
            trayIcon.Visible = false;
            try { agentTask.Wait(1000); } catch { }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }
}

internal sealed class ControlWindow : Window
{
    private readonly AgentConfig _config;
    private readonly string _configPath;
    private readonly RelayClient _client;
    private readonly Func<bool> _isStartupEnabled;
    private readonly Action<bool> _setStartupEnabled;
    private readonly Action _onRestartAgent;
    private readonly Action _onExitApp;

    private readonly TextBlock _statusText;
    private readonly System.Windows.Controls.TextBox _relayBox;
    private readonly System.Windows.Controls.Image _qrImage;
    private readonly TextBlock _pinText;
    private readonly StackPanel _qrPanel;
    private readonly StackPanel _phonesList;
    private readonly System.Windows.Controls.CheckBox _startupCheck;
    private readonly System.Windows.Controls.CheckBox _inputCheck;
    private readonly System.Windows.Controls.CheckBox _screenCheck;
    private readonly System.Windows.Controls.CheckBox _filesCheck;
    private readonly System.Windows.Controls.CheckBox _camCheck;
    private readonly System.Windows.Controls.CheckBox _termCheck;
    private bool _exiting;

    public ControlWindow(
        AgentConfig config,
        string configPath,
        RelayClient client,
        Func<bool> isStartupEnabled,
        Action<bool> setStartupEnabled,
        Action onRestartAgent,
        Action onExitApp)
    {
        _config = config;
        _configPath = configPath;
        _client = client;
        _isStartupEnabled = isStartupEnabled;
        _setStartupEnabled = setStartupEnabled;
        _onRestartAgent = onRestartAgent;
        _onExitApp = onExitApp;

        Title = $"Backdoor PC — {config.DeviceName}";
        Width = 440;
        Height = 620;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(18, 20, 26));
        Foreground = System.Windows.Media.Brushes.White;

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var root = new StackPanel { Margin = new Thickness(16) };
        scroll.Content = root;
        Content = scroll;

        // Header + Status
        root.Children.Add(new TextBlock
        {
            Text = $"Backdoor ({config.DeviceId})",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Foreground = System.Windows.Media.Brushes.White
        });
        _statusText = new TextBlock
        {
            Text = client.StatusSummary,
            Margin = new Thickness(0, 4, 0, 12),
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 181, 246))
        };
        root.Children.Add(_statusText);

        // Relay Mode
        root.Children.Add(MakeSectionTitle("Relay Connection"));
        var modeRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 6) };
        var usbBtn = MakeButton("Local USB (localhost:8080)", (_, _) =>
        {
            _relayBox!.Text = "ws://localhost:8080/ws";
            ApplyRelay();
        });
        var startUsbBtn = MakeButton("Start USB Relay", (_, _) => LaunchLocalUsbRelay());
        startUsbBtn.Margin = new Thickness(8, 0, 0, 0);
        modeRow.Children.Add(usbBtn);
        modeRow.Children.Add(startUsbBtn);
        root.Children.Add(modeRow);

        var relayRow = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        relayRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        relayRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _relayBox = new System.Windows.Controls.TextBox
        {
            Text = config.RelayUrl,
            Padding = new Thickness(6),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 34, 43)),
            Foreground = System.Windows.Media.Brushes.White,
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(65, 72, 88))
        };
        var applyBtn = MakeButton("Save & Connect", (_, _) => ApplyRelay());
        applyBtn.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_relayBox, 0);
        Grid.SetColumn(applyBtn, 1);
        relayRow.Children.Add(_relayBox);
        relayRow.Children.Add(applyBtn);
        root.Children.Add(relayRow);

        // Pair QR
        root.Children.Add(MakeSectionTitle("Pair Phone"));
        var pairRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 8) };
        var genQrBtn = MakeButton("Show Pair QR & PIN", (_, _) => ShowPairQr());
        var hideQrBtn = MakeButton("Hide QR", (_, _) =>
        {
            _client.StopDynamicPairing();
            _qrPanel!.Visibility = Visibility.Collapsed;
        });
        hideQrBtn.Margin = new Thickness(8, 0, 0, 0);
        pairRow.Children.Add(genQrBtn);
        pairRow.Children.Add(hideQrBtn);
        root.Children.Add(pairRow);

        _qrPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 12) };
        var qrBorder = new Border
        {
            Background = System.Windows.Media.Brushes.White,
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        _qrImage = new System.Windows.Controls.Image { Width = 190, Height = 190 };
        qrBorder.Child = _qrImage;
        _pinText = new TextBlock
        {
            Margin = new Thickness(0, 6, 0, 0),
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(129, 212, 250))
        };
        _qrPanel.Children.Add(qrBorder);
        _qrPanel.Children.Add(_pinText);
        root.Children.Add(_qrPanel);

        // Paired Phones + Disconnect
        root.Children.Add(MakeSectionTitle("Paired Phones"));
        _phonesList = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        root.Children.Add(_phonesList);

        var discRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        var discAllBtn = MakeButton("Disconnect All Active", (_, _) => _ = Task.Run(() => _client.DisconnectAllAsync()));
        discAllBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(140, 45, 45));
        discRow.Children.Add(discAllBtn);
        root.Children.Add(discRow);

        // Permissions & Startup
        root.Children.Add(MakeSectionTitle("Startup & Permissions"));
        _startupCheck = MakeCheck("Auto-start on Windows login", _isStartupEnabled(), v => _setStartupEnabled(v));
        _inputCheck = MakeCheck("Allow Mouse / Keyboard", config.Permissions.Input, v => { config.Permissions.Input = v; config.Save(configPath); });
        _screenCheck = MakeCheck("Allow Fullscreen View", config.Permissions.ScreenView, v => { config.Permissions.ScreenView = v; config.Save(configPath); });
        _filesCheck = MakeCheck("Allow File Explorer", config.Permissions.FileExplorer, v => { config.Permissions.FileExplorer = v; config.Save(configPath); });
        _camCheck = MakeCheck("Allow PC Camera", config.Permissions.Camera, v => { config.Permissions.Camera = v; config.Save(configPath); });
        _termCheck = MakeCheck("Allow PC Terminal", config.Permissions.Terminal, v => { config.Permissions.Terminal = v; config.Save(configPath); });

        root.Children.Add(_startupCheck);
        root.Children.Add(_inputCheck);
        root.Children.Add(_screenCheck);
        root.Children.Add(_filesCheck);
        root.Children.Add(_camCheck);
        root.Children.Add(_termCheck);

        // Footer
        var footer = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        var hideBtn = MakeButton("Minimize to Tray", (_, _) => Hide());
        var quitBtn = MakeButton("Quit Agent", (_, _) => { _exiting = true; _onExitApp(); });
        quitBtn.Margin = new Thickness(8, 0, 0, 0);
        footer.Children.Add(hideBtn);
        footer.Children.Add(quitBtn);
        root.Children.Add(footer);

        _client.StateChanged += () => Dispatcher.BeginInvoke(RefreshUi);
        Closing += (_, e) =>
        {
            if (!_exiting)
            {
                e.Cancel = true;
                Hide();
            }
        };
    }

    public void RefreshUi()
    {
        _statusText.Text = _client.StatusSummary;
        _startupCheck.IsChecked = _isStartupEnabled();
        _phonesList.Children.Clear();
        if (_config.PairedPhones.Count == 0)
        {
            _phonesList.Children.Add(new TextBlock
            {
                Text = "No paired phones yet.",
                Foreground = System.Windows.Media.Brushes.Gray
            });
            return;
        }

        foreach (var phone in _config.PairedPhones.ToList())
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = $"{phone.Name} ({phone.PhoneId})",
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = System.Windows.Media.Brushes.White
            };
            var revokeBtn = MakeButton("Revoke", (_, _) =>
            {
                _config.PairedPhones.RemoveAll(p => p.PhoneId == phone.PhoneId);
                _config.Save(_configPath);
                _ = Task.Run(() => _client.DisconnectAllAsync());
                RefreshUi();
            });
            Grid.SetColumn(label, 0);
            Grid.SetColumn(revokeBtn, 1);
            row.Children.Add(label);
            row.Children.Add(revokeBtn);
            _phonesList.Children.Add(row);
        }
    }

    private void ApplyRelay()
    {
        var url = _relayBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url)) return;
        _config.RelayUrl = url;
        _config.Save(_configPath);
        _onRestartAgent();
        RefreshUi();
    }

    private void ShowPairQr()
    {
        var (pin, pngBytes) = _client.StartDynamicPairing();
        using var ms = new MemoryStream(pngBytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();

        _qrImage.Source = bmp;
        _pinText.Text = $"Device: {_config.DeviceId}   |   PIN: {pin}";
        _qrPanel.Visibility = Visibility.Visible;
    }

    private static void LaunchLocalUsbRelay()
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            var repoRoot = Path.GetFullPath(Path.Combine(dir, "..", "..", "..", ".."));
            var bat = Path.Combine(repoRoot, "1-start-relay-usb.bat");
            if (File.Exists(bat))
            {
                Process.Start(new ProcessStartInfo(bat) { UseShellExecute = true });
            }
            else
            {
                System.Windows.MessageBox.Show($"Could not find {bat}", "Backdoor");
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "Backdoor");
        }
    }

    private static TextBlock MakeSectionTitle(string text) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        FontSize = 13,
        Margin = new Thickness(0, 6, 0, 2),
        Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(180, 190, 210))
    };

    private static System.Windows.Controls.Button MakeButton(string text, RoutedEventHandler onClick)
    {
        var btn = new System.Windows.Controls.Button
        {
            Content = text,
            Padding = new Thickness(10, 5, 10, 5),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(48, 56, 72)),
            Foreground = System.Windows.Media.Brushes.White,
            BorderThickness = new Thickness(0)
        };
        btn.Click += onClick;
        return btn;
    }

    private static System.Windows.Controls.CheckBox MakeCheck(string text, bool initial, Action<bool> onChanged)
    {
        var cb = new System.Windows.Controls.CheckBox
        {
            Content = text,
            IsChecked = initial,
            Foreground = System.Windows.Media.Brushes.White,
            Margin = new Thickness(0, 3, 0, 3)
        };
        cb.Checked += (_, _) => onChanged(true);
        cb.Unchecked += (_, _) => onChanged(false);
        return cb;
    }
}
