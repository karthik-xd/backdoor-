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

            using var embeddedServer = new EmbeddedRelayServer(8080);
            embeddedServer.Start();
            using var internetRelay = new InternetRelayService();
            var client = new RelayClient(config, configPath);
            if (!config.AutoInternetTunnel &&
                embeddedServer.IsListening &&
                config.RelayUrl.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) &&
                config.RelayUrl.Contains(":8080/ws", StringComparison.OrdinalIgnoreCase))
            {
                client.LocalSocketUrlOverride = "ws://127.0.0.1:8080/ws";
            }
            var agentCts = new CancellationTokenSource();
            var agentTask = config.AutoInternetTunnel
                ? Task.CompletedTask
                : Task.Run(() => client.RunAsync(agentCts.Token));

            ControlWindow? window = null;
            void RestartAgent()
            {
                agentCts.Cancel();
                agentCts = new CancellationTokenSource();
                agentTask = Task.Run(() => client.RunAsync(agentCts.Token));
            }

            Task? inFlightInternet = null;
            var internetGate = new object();

            Task ActivateInternetTunnelAsync(bool showQrIfUnpaired)
            {
                lock (internetGate)
                {
                    if (inFlightInternet is { IsCompleted: false })
                        return inFlightInternet;
                    inFlightInternet = RunAsync();
                    return inFlightInternet;
                }

                async Task RunAsync()
                {
                    void SetWindowStatus(string msg) => app.Dispatcher.BeginInvoke(() => window?.SetTransientStatus(msg));
                    var wssUrl = await internetRelay.StartInternetTunnelAsync(config, SetWindowStatus, CancellationToken.None);
                    config.RelayUrl = wssUrl;
                    config.AutoInternetTunnel = true;
                    config.Save(configPath);
                    client.LocalSocketUrlOverride = "ws://127.0.0.1:8080/ws";
                    RestartAgent();
                    await app.Dispatcher.BeginInvoke(() => window?.OnInternetTunnelStarted(wssUrl, showQrIfUnpaired && config.PairedPhones.Count == 0));
                }
            }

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
                            embeddedServer,
                            internetRelay,
                            isStartupEnabled,
                            setStartupEnabled,
                            onRestartAgent: RestartAgent,
                            onActivateInternet: () => ActivateInternetTunnelAsync(showQrIfUnpaired: true),
                            onExitApp: () =>
                            {
                                agentCts.Cancel();
                                internetRelay.Dispose();
                                embeddedServer.Dispose();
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

            client.ApprovalHandler = (_, _) =>
            {
                app.Dispatcher.Invoke(() => window?.HideQrAfterPair());
                return Task.FromResult(true);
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

            if (config.AutoInternetTunnel)
            {
                _ = Task.Run(async () =>
                {
                    try { await ActivateInternetTunnelAsync(showQrIfUnpaired: startWindowVisible); }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[internet] Auto-start failed: {ex.Message}");
                        RestartAgent();
                    }
                });
            }

            _ = Task.Run(async () =>
            {
                var lastPublishUtc = DateTime.UtcNow;
                while (!signalCts.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), signalCts.Token);
                    if (!config.AutoInternetTunnel) continue;

                    if (!internetRelay.IsTunnelAlive)
                    {
                        try
                        {
                            Console.WriteLine("[internet] Tunnel exited; self-healing...");
                            await ActivateInternetTunnelAsync(showQrIfUnpaired: false);
                            lastPublishUtc = DateTime.UtcNow;
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[internet] Self-heal retry error: {ex.Message}");
                        }
                    }
                    else if ((DateTime.UtcNow - lastPublishUtc) >= TimeSpan.FromHours(4) &&
                             config.RelayUrl.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
                    {
                        await internetRelay.PublishRelayDiscoveryAsync(config, config.RelayUrl, signalCts.Token);
                        lastPublishUtc = DateTime.UtcNow;
                    }
                }
            }, signalCts.Token);

            app.Run();
            signalCts.Cancel();
            agentCts.Cancel();
            internetRelay.Dispose();
            embeddedServer.Dispose();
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
    private readonly EmbeddedRelayServer _embeddedServer;
    private readonly InternetRelayService _internetRelay;
    private readonly Func<bool> _isStartupEnabled;
    private readonly Action<bool> _setStartupEnabled;
    private readonly Action _onRestartAgent;
    private readonly Func<Task> _onActivateInternet;
    private readonly Action _onExitApp;

    private readonly TextBlock _statusText;
    private readonly TextBlock _ramText;
    private readonly System.Windows.Controls.TextBox _relayBox;
    private readonly System.Windows.Controls.Button _internetBtn;
    private readonly System.Windows.Controls.Image _qrImage;
    private readonly TextBlock _pinText;
    private readonly StackPanel _qrPanel;
    private readonly StackPanel _phonesList;
    private readonly System.Windows.Controls.CheckBox _startupCheck;
    private readonly System.Windows.Threading.DispatcherTimer _ramTimer;
    private bool _exiting;

    public ControlWindow(
        AgentConfig config,
        string configPath,
        RelayClient client,
        EmbeddedRelayServer embeddedServer,
        InternetRelayService internetRelay,
        Func<bool> isStartupEnabled,
        Action<bool> setStartupEnabled,
        Action onRestartAgent,
        Func<Task> onActivateInternet,
        Action onExitApp)
    {
        _config = config;
        _configPath = configPath;
        _client = client;
        _embeddedServer = embeddedServer;
        _internetRelay = internetRelay;
        _isStartupEnabled = isStartupEnabled;
        _setStartupEnabled = setStartupEnabled;
        _onRestartAgent = onRestartAgent;
        _onActivateInternet = onActivateInternet;
        _onExitApp = onExitApp;

        Title = $"Backdoor PC — {config.DeviceName}";
        Width = 460;
        Height = 640;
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
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 2),
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 181, 246))
        };
        root.Children.Add(_statusText);

        _ramText = new TextBlock
        {
            Text = FormatServerRamStatus(),
            Margin = new Thickness(0, 0, 0, 12),
            FontSize = 12,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(160, 174, 192))
        };
        root.Children.Add(_ramText);

        // Relay Mode
        root.Children.Add(MakeSectionTitle("PC Server Mode (Host on this PC, <= 500 MB RAM)"));
        var modeRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 6) };
        var lanBtn = MakeButton("Use PC Server (LAN)", (_, _) => ActivateLanServerMode(), accent: true);
        _internetBtn = MakeButton("Use Internet (Free)", async (_, _) => await StartInternetFromUiAsync());
        _internetBtn.Margin = new Thickness(8, 0, 0, 0);
        var usbBtn = MakeButton("Use Local USB", (_, _) =>
        {
            _internetRelay.StopTunnelOnly();
            _client.LocalSocketUrlOverride = _embeddedServer.IsListening ? "ws://127.0.0.1:8080/ws" : null;
            _config.AutoInternetTunnel = false;
            _config.Save(_configPath);
            _relayBox!.Text = "ws://localhost:8080/ws";
            ApplyRelay();
        });
        usbBtn.Margin = new Thickness(8, 0, 0, 0);
        var startUsbBtn = MakeButton("ADB Forward", (_, _) => LaunchLocalUsbRelay());
        startUsbBtn.Margin = new Thickness(8, 6, 0, 0);
        modeRow.Children.Add(lanBtn);
        modeRow.Children.Add(_internetBtn);
        modeRow.Children.Add(usbBtn);
        modeRow.Children.Add(startUsbBtn);
        root.Children.Add(modeRow);

        var relayRow = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        relayRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        relayRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _relayBox = new System.Windows.Controls.TextBox
        {
            Text = config.RelayUrl,
            Padding = new Thickness(8, 6, 8, 6),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 34, 43)),
            Foreground = System.Windows.Media.Brushes.White,
            CaretBrush = System.Windows.Media.Brushes.White,
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(65, 72, 88))
        };
        var applyBtn = MakeButton("Save & Connect", (_, _) => ApplyRelay(), accent: true);
        applyBtn.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_relayBox, 0);
        Grid.SetColumn(applyBtn, 1);
        relayRow.Children.Add(_relayBox);
        relayRow.Children.Add(applyBtn);
        root.Children.Add(relayRow);

        // Pair QR
        root.Children.Add(MakeSectionTitle("Pair Phone"));
        var pairRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 8) };
        var genQrBtn = MakeButton("Show Pair QR & PIN", (_, _) => ShowPairQr(), accent: true);
        var hideQrBtn = MakeButton("Hide QR", (_, _) => HideQrAfterPair());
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
            TextWrapping = TextWrapping.Wrap,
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
        var discAllBtn = MakeButton("Disconnect All Active", (_, _) => _ = Task.Run(() => _client.DisconnectAllAsync()), danger: true);
        discRow.Children.Add(discAllBtn);
        root.Children.Add(discRow);

        // Permissions & Startup
        root.Children.Add(MakeSectionTitle("Startup & Permissions"));
        _startupCheck = MakeCheck("Auto-start on Windows login", _isStartupEnabled(), v => _setStartupEnabled(v));
        root.Children.Add(_startupCheck);
        root.Children.Add(MakeCheck("Allow Mouse / Keyboard", config.Permissions.Input, v => { config.Permissions.Input = v; config.Save(configPath); }));
        root.Children.Add(MakeCheck("Allow Fullscreen View", config.Permissions.ScreenView, v => { config.Permissions.ScreenView = v; config.Save(configPath); }));
        root.Children.Add(MakeCheck("Allow File Explorer", config.Permissions.FileExplorer, v => { config.Permissions.FileExplorer = v; config.Save(configPath); }));
        root.Children.Add(MakeCheck("Allow PC Camera", config.Permissions.Camera, v => { config.Permissions.Camera = v; config.Save(configPath); }));
        root.Children.Add(MakeCheck("Allow PC Terminal", config.Permissions.Terminal, v => { config.Permissions.Terminal = v; config.Save(configPath); }));

        // Footer
        var footer = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        var hideBtn = MakeButton("Minimize to Tray", (_, _) => Hide());
        var logBtn = MakeButton("Open Log", (_, _) => OpenAgentLog());
        logBtn.Margin = new Thickness(8, 0, 0, 0);
        var quitBtn = MakeButton("Quit Agent", (_, _) => { _exiting = true; _onExitApp(); }, danger: true);
        quitBtn.Margin = new Thickness(8, 0, 0, 0);
        footer.Children.Add(hideBtn);
        footer.Children.Add(logBtn);
        footer.Children.Add(quitBtn);
        root.Children.Add(footer);

        _client.StateChanged += () => Dispatcher.BeginInvoke(RefreshUi);
        _ramTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _ramTimer.Tick += (_, _) => _ramText.Text = FormatServerRamStatus();
        _ramTimer.Start();
        Closing += (_, e) =>
        {
            if (!_exiting)
            {
                e.Cancel = true;
                Hide();
            }
            else
            {
                _ramTimer.Stop();
            }
        };
    }

    private string FormatServerRamStatus()
    {
        var serverState = _embeddedServer.IsListening ? $"Port {_embeddedServer.Port} Live" : "External Port 8080";
        return $"PC Server: {serverState}   |   RAM: {EmbeddedRelayServer.GetCurrentRamMb()} MB / {EmbeddedRelayServer.MaxMemoryMb} MB max";
    }

    private void ActivateLanServerMode()
    {
        _internetRelay.StopTunnelOnly();
        _config.AutoInternetTunnel = false;
        var lanIp = EmbeddedRelayServer.GetPreferredLanIpv4() ?? "127.0.0.1";
        var lanUrl = $"ws://{lanIp}:8080/ws";
        _client.LocalSocketUrlOverride = _embeddedServer.IsListening ? "ws://127.0.0.1:8080/ws" : null;
        _relayBox.Text = lanUrl;
        _config.RelayUrl = lanUrl;
        _config.Save(_configPath);
        _onRestartAgent();
        RefreshUi();
        if (_config.PairedPhones.Count == 0)
        {
            ShowPairQr();
        }
    }

    public void SetTransientStatus(string message)
    {
        _statusText.Text = message;
        _statusText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 213, 79));
    }

    public void OnInternetTunnelStarted(string wssUrl, bool openQr)
    {
        _relayBox.Text = wssUrl;
        RefreshUi();
        if (openQr) ShowPairQr();
    }

    private async Task StartInternetFromUiAsync()
    {
        _internetBtn.IsEnabled = false;
        _internetBtn.Content = "Starting...";
        try
        {
            await _onActivateInternet();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Could not start internet tunnel:\n{ex.Message}", "Backdoor");
            RefreshUi();
        }
        finally
        {
            _internetBtn.IsEnabled = true;
            _internetBtn.Content = "Use Internet (Free)";
        }
    }

    public void HideQrAfterPair()
    {
        _client.StopDynamicPairing();
        _qrPanel.Visibility = Visibility.Collapsed;
    }

    public void RefreshUi()
    {
        _ramText.Text = FormatServerRamStatus();
        _statusText.Text = _client.StatusSummary;
        _statusText.Foreground = _client.ActivePhoneName is not null
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(102, 187, 106))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 181, 246));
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

    private static string NormalizeRelayUrl(string raw)
    {
        var url = raw.Trim().TrimEnd('/');
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "wss://" + url["https://".Length..];
        else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            url = "ws://" + url["http://".Length..];
        else if (!url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) &&
                 !url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            url = "wss://" + url;

        if (!url.EndsWith("/ws", StringComparison.OrdinalIgnoreCase))
            url += "/ws";
        return url;
    }

    private void ApplyRelay()
    {
        var raw = _relayBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;
        var normalized = NormalizeRelayUrl(raw);
        _relayBox.Text = normalized;
        if (!string.Equals(_config.RelayUrl, normalized, StringComparison.Ordinal))
        {
            var isLocalEmbedded = _embeddedServer.IsListening &&
                                  normalized.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) &&
                                  normalized.Contains(":8080/ws", StringComparison.OrdinalIgnoreCase);
            var isTunnel = normalized.Contains(".trycloudflare.com", StringComparison.OrdinalIgnoreCase) ||
                           normalized.Contains("pinggy", StringComparison.OrdinalIgnoreCase);
            if (!isLocalEmbedded && !isTunnel)
            {
                _client.LocalSocketUrlOverride = null;
            }
            else if (_embeddedServer.IsListening)
            {
                _client.LocalSocketUrlOverride = "ws://127.0.0.1:8080/ws";
            }
            _config.RelayUrl = normalized;
            _config.Save(_configPath);
            _onRestartAgent();
        }
        RefreshUi();
    }

    private void ShowPairQr()
    {
        ApplyRelay();
        var (pin, pngBytes) = _client.StartDynamicPairing();
        using var ms = new MemoryStream(pngBytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();

        _qrImage.Source = bmp;
        _pinText.Text = $"Relay: {_config.RelayUrl}\nDevice: {_config.DeviceId}   |   PIN: {pin}";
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

    private static void OpenAgentLog()
    {
        try
        {
            var logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PcRemoteControl", "agent.log");
            if (File.Exists(logPath))
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{logPath}\""));
        }
        catch { }
    }

    private static TextBlock MakeSectionTitle(string text) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        FontSize = 13,
        Margin = new Thickness(0, 6, 0, 2),
        Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(180, 190, 210))
    };

    private static System.Windows.Controls.Button MakeButton(string text, RoutedEventHandler onClick, bool accent = false, bool danger = false)
    {
        var normalBg = danger
            ? System.Windows.Media.Color.FromRgb(165, 48, 48)
            : accent
                ? System.Windows.Media.Color.FromRgb(37, 99, 235)
                : System.Windows.Media.Color.FromRgb(48, 56, 72);
        var hoverBg = danger
            ? System.Windows.Media.Color.FromRgb(195, 62, 62)
            : accent
                ? System.Windows.Media.Color.FromRgb(59, 130, 246)
                : System.Windows.Media.Color.FromRgb(68, 79, 100);

        var template = new ControlTemplate(typeof(System.Windows.Controls.Button));
        var borderFactory = new FrameworkElementFactory(typeof(Border), "bd");
        borderFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(normalBg));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        borderFactory.SetValue(Border.PaddingProperty, new Thickness(10, 6, 10, 6));
        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        cpFactory.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(cpFactory);
        template.VisualTree = borderFactory;

        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(hoverBg), "bd"));
        template.Triggers.Add(hoverTrigger);

        var btn = new System.Windows.Controls.Button
        {
            Content = text,
            Foreground = System.Windows.Media.Brushes.White,
            Cursor = System.Windows.Input.Cursors.Hand,
            Template = template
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
