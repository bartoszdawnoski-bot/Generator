using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Winder.Core.GCode;
using Winder.Core.Geometry;
using Winder.Core.Models;
using Winder.Core.Planning;
using Winder.Simulator;
using Winder.UI.Rendering;
using Winder.UI.Services;

namespace Winder.UI;

public partial class MainWindow : Window
{
    private readonly WinderApiClient _api = new();
    private readonly WinderWebSocketClient _ws = new();
    private readonly Planner _planner = new();
    private readonly GCodeGenerator _gcodeGenerator = new();
    private readonly GCodeSimulator _simulator = new();
    private readonly WinderScene3DController _scene3D;
    private readonly DispatcherTimer _recalcTimer;

    private FirmwareConfigDto? _lastFirmwareConfig;
    private MachineConfig _machineConfig = new();
    private WindingPlan? _currentPlan;
    private List<string> _currentGCode = new();

    // Stan wysyłania G-Code i pauzy
    private const int MaxInFlightPackets = 64;
    private SemaphoreSlim? _ackWindow;
    private CancellationTokenSource? _streamCts;
    private volatile bool _isStreaming;
    private volatile bool _isStreamPaused;
    private int _ackedPackets;

    // Stan suwaka animacji 3D (ochrona przed pętlą zwrotną zdarzeń)
    private bool _updatingSliderFromAnim;

    // Ostatnie pozycje z telemetrii (pod JOG i tryb 3D Na żywo)
    private double _liveX;
    private double _liveY;

    public MainWindow()
    {
        InitializeComponent();

        _scene3D = new WinderScene3DController(Viewport3D);
        _scene3D.ProgressChanged += OnAnimProgressChanged;

        _recalcTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _recalcTimer.Tick += (_, _) =>
        {
            _recalcTimer.Stop();
            RecalculatePlan();
        };

        HookEvents();
        UpdateDynamicPanels();
        RecalculatePlan();
    }

    // =========================================================================
    // 1. PODPIĘCIE ZDARZEŃ
    // =========================================================================

    private void HookEvents()
    {
        // Zdarzenia WebSocket (z wątku tła -> zawsze przez Dispatcher)
        _ws.ConnChang += OnWsConnectionChanged;
        _ws.MessageRec += OnWsMessageReceived;

        // Górny pasek
        BtnDiscover.Click += async (_, _) => await ConnectFlowAsync(_api.DiscoverAsync());
        BtnConnect.Click += async (_, _) => await ConnectFlowAsync(_api.ConnectDirectAsync(TxtHost.Text));
        BtnPauseStream.Click += OnPauseStreamClick;
        BtnAbort.Click += OnAbortClick;

        // Sterowanie animacją 3D
        BtnPlayPause.Click += (_, _) =>
        {
            _scene3D.TogglePlayPause();
            BtnPlayPause.Content = _scene3D.IsPlaying ? "Pauza" : "Play";
        };

        BtnResetAnim.Click += (_, _) =>
        {
            _scene3D.ResetAnimation();
            BtnPlayPause.Content = "Play";
        };

        CmbAnimSpeed.SelectionChanged += (_, _) =>
        {
            string? text = (CmbAnimSpeed.SelectedItem as ComboBoxItem)?.Content?.ToString();
            double mult = text switch
            {
                "5x" => 5.0,
                "20x" => 20.0,
                _ => 1.0
            };
            _scene3D.SetSpeedMultiplier(mult);
        };

        SldProgress.ValueChanged += (_, e) =>
        {
            if (_updatingSliderFromAnim)
                return;

            _scene3D.SeekNormalized(e.NewValue / 100.0);
        };

        RbModeSim.Checked += (_, _) => SetView3DMode(live: false);
        RbModeLive.Checked += (_, _) => SetView3DMode(live: true);

        // Sterowanie JOG
        BtnJogXPlus.Click += async (_, _) => await SendJogAxisAsync("X", +1);
        BtnJogXMinus.Click += async (_, _) => await SendJogAxisAsync("X", -1);
        BtnJogYPlus.Click += async (_, _) => await SendJogAxisAsync("Y", +1);
        BtnJogYMinus.Click += async (_, _) => await SendJogAxisAsync("Y", -1);
        BtnHome.Click += async (_, _) => await SendHomeAsync();

        // Zakładka konfiguracji
        BtnConfigRefresh.Click += async (_, _) => await RefreshConfigFromPicoAsync();
        BtnConfigSave.Click += async (_, _) => await SaveConfigToPicoAsync();

        // Wysyłanie G-Code i ręczna konsola
        BtnSendGCode.Click += async (_, _) => await StreamGCodeAsync();
        BtnSendRaw.Click += async (_, _) => await SendRawCommandAsync();
        TxtRawCommand.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
                await SendRawCommandAsync();
        };

        // Przełączanie dynamicznych paneli trybów
        CmbBobbinType.SelectionChanged += (_, _) => { UpdateDynamicPanels(); ScheduleRecalc(); };
        CmbWindingMode.SelectionChanged += (_, _) => { UpdateDynamicPanels(); ScheduleRecalc(); };
        CmbTargetType.SelectionChanged += (_, _) => { UpdateDynamicPanels(); ScheduleRecalc(); };
        CmbAlignment.SelectionChanged += (_, _) => ScheduleRecalc();

        // Reaktywne pola parametrów cewki i kalibracji hamulca
        TextBox[] reactiveInputs =
        [
            TxtWindowWidth, TxtFlangeThickness,
            TxtRoundCoreDiameter, TxtRoundFlangeDiameter,
            TxtSquareCoreWidth, TxtSquareCoreHeight, TxtSquareMaxBuildHeight, TxtSquareCornerRadius, TxtSegmentsPerTurnSquare,
            TxtWireBareDiameter, TxtWireOuterDiameter, TxtPackingTolerance, TxtTargetStressMPa, TxtResistivity,
            TxtCrossoverAngleDeg, TxtBobbinFillFactor, TxtTargetTurns, TxtTargetLayers, TxtActiveZoneWidthMm,
            TxtTargetLinearSpeed, TxtMaxSpindleRpm, TxtStartOffsetMm, TxtBacklashXMm, TxtTensionOverrideGrams, TxtTensionTaperFactor,
            CfgBrakeCoeffA, CfgBrakeCoeffB, CfgBrakeCoeffC, CfgBrakeMinCurr, CfgBrakeMaxCurr
        ];

        foreach (var tb in reactiveInputs)
            tb.TextChanged += (_, _) => ScheduleRecalc();
    }

    private void SetView3DMode(bool live)
    {
        if (_scene3D is null)
            return;

        _scene3D.SetLiveMode(live);
        BtnPlayPause.IsEnabled = !live;
        BtnResetAnim.IsEnabled = !live;
        SldProgress.IsEnabled = !live;
        CmbAnimSpeed.IsEnabled = !live;
        BtnPlayPause.Content = "Play";

        if (live)
        {
            TxtAnimProgress.Text = "LIVE";
            _scene3D.UpdateLivePose(_liveX, _liveY);
        }
    }

    private void OnAnimProgressChanged(double progress01, double currentSec, double totalSec)
    {
        _updatingSliderFromAnim = true;
        try
        {
            SldProgress.Value = progress01 * 100.0;
            TxtAnimProgress.Text = $"{progress01 * 100.0:0}% ({FormatTime(currentSec)} / {FormatTime(totalSec)})";
            if (!_scene3D.IsPlaying)
                BtnPlayPause.Content = "Play";
        }
        finally
        {
            _updatingSliderFromAnim = false;
        }
    }

    // =========================================================================
    // 2. POŁĄCZENIE HTTP + WEBSOCKET I TELEMETRIA
    // =========================================================================

    private async Task ConnectFlowAsync(Task<ConnectedWinder?> connectTask)
    {
        BtnDiscover.IsEnabled = false;
        BtnConnect.IsEnabled = false;
        SetStatus("Szukam nawijarki...", Brushes.DarkGoldenrod);

        try
        {
            var winder = await connectTask;
            if (winder is null)
            {
                SetStatus("Nie znaleziono nawijarki", Brushes.Firebrick);
                AppendLog("[SYS] Brak odpowiedzi z nawijarki.");
                return;
            }

            TxtHost.Text = winder.Host;
            ApplyFirmwareConfigToUi(winder.Config);
            AppendLog($"[SYS] Połączono HTTP: {winder.Host} (FW: {winder.Info?.Version ?? "?"})");

            SetStatus($"HTTP OK ({winder.Host}), łączę WS...", Brushes.DarkGoldenrod);

            bool wsOk = await _ws.ConnAsync(winder.WebSocketUri);
            if (!wsOk)
            {
                SetStatus($"HTTP OK ({winder.Host}), błąd WS", Brushes.DarkOrange);
                AppendLog($"[SYS] Nie udało się otworzyć WebSocket: {winder.WebSocketUri}");
            }
        }
        catch (Exception ex)
        {
            SetStatus("Błąd połączenia", Brushes.Firebrick);
            AppendLog($"[ERR] {ex.Message}");
        }
        finally
        {
            BtnDiscover.IsEnabled = true;
            BtnConnect.IsEnabled = true;
        }
    }

    private void OnWsConnectionChanged(bool connected)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (connected)
            {
                string host = _api.Current?.Host ?? TxtHost.Text;
                string ver = _api.Current?.Info?.Version ?? "";
                SetStatus(string.IsNullOrWhiteSpace(ver) ? $"Połączono ({host})" : $"Połączono: {host} ({ver})", Brushes.ForestGreen);
                AppendLog("[WS] Połączenie otwarte.");
            }
            else
            {
                SetStatus("Rozłączono", Brushes.DimGray);
                AppendLog("[WS] Połączenie zamknięte.");
                StopStreamingInternal();
            }
        });
    }

    private void OnWsMessageReceived(string message)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (!TryHandleTelemetryJson(message))
                AppendLog($"[RX] {message}");
        });
    }

    private bool TryHandleTelemetryJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw[0] != '{')
            return false;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            // 1. ACK z Pico (MachineStatus::to_json -> {"t":1,"s":"OK","i":12,"a":true})
            if (root.TryGetProperty("a", out var ackProp) && ackProp.ValueKind == JsonValueKind.True)
            {
                Interlocked.Increment(ref _ackedPackets);
                try { _ackWindow?.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { }
                return true;
            }

            // 2. Log tekstowy z web_log() -> {"log":"..."}
            if (root.TryGetProperty("log", out var logProp) && logProp.ValueKind == JsonValueKind.String)
            {
                AppendLog($"[PICO] {logProp.GetString()}");
                return true;
            }

            // 3. Ramka E-STOP z send_stop() -> {"msgType":15,...}
            if (TryGetInt(root, out int msgType, "msgType", "t") && msgType == 0xF)
            {
                AppendLog($"[RX-STOP] E-STOP z nawijarki");
                StopStreamingInternal();
                return true;
            }

            // 4. Telemetria (msgType == 0x10)
            bool anyTelemetryField = false;
            bool poseUpdated = false;

            if (TryGetDouble(root, out double x, "posX", "x", "pos_x"))
            {
                _liveX = x;
                TxtPosX.Text = $"{x:0.00} mm";
                anyTelemetryField = true;
                poseUpdated = true;
            }

            if (TryGetDouble(root, out double y, "posY", "y", "pos_y"))
            {
                _liveY = y;
                TxtPosY.Text = $"{y:0.00} obr";
                anyTelemetryField = true;
                poseUpdated = true;
            }

            if (TryGetDouble(root, out double z, "tensionZ_g", "z", "tension"))
            {
                TxtPosZ.Text = $"{z:0.0} g";
                anyTelemetryField = true;
            }

            if (TryGetDouble(root, out double cx, "curr_x", "currX"))
            {
                TxtCurrX.Text = $"{cx:0} mA";
                anyTelemetryField = true;
            }

            if (TryGetDouble(root, out double cy, "curr_y", "currY"))
            {
                TxtCurrY.Text = $"{cy:0} mA";
                anyTelemetryField = true;
            }

            if (TryGetString(root, out string? state, "state", "status") && !string.IsNullOrWhiteSpace(state))
            {
                TxtMachineState.Text = state;
                anyTelemetryField = true;
            }

            if (poseUpdated && _scene3D.IsLiveMode)
                _scene3D.UpdateLivePose(_liveX, _liveY);

            return anyTelemetryField;
        }
        catch
        {
            return false;
        }
    }

    // =========================================================================
    // 3. WYSYŁANIE G-CODE, PAUZA I ABORT
    // =========================================================================

    private async Task StreamGCodeAsync()
    {
        if (_isStreaming)
            return;

        if (!_ws.isConn)
        {
            AppendLog("[SYS] Najpierw połącz się z nawijarką (WebSocket nieaktywny).");
            return;
        }

        if (_currentGCode.Count == 0)
        {
            AppendLog("[SYS] Brak wygenerowanego G-Code do wysłania.");
            return;
        }

        var linesToSend = _currentGCode.ToList();
        _streamCts?.Dispose();
        _streamCts = new CancellationTokenSource();
        var ct = _streamCts.Token;

        _ackWindow?.Dispose();
        _ackWindow = new SemaphoreSlim(MaxInFlightPackets, MaxInFlightPackets);
        _ackedPackets = 0;

        _isStreaming = true;
        _isStreamPaused = false;
        BtnSendGCode.IsEnabled = false;
        BtnPauseStream.IsEnabled = true;
        UpdatePauseButtonVisual();

        AppendLog($"[TX] Start programu ({linesToSend.Count} linii, okno: {MaxInFlightPackets})...");

        try
        {
            for (int i = 0; i < linesToSend.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                // PAUZA — nie wysyłamy nowych pakietów (kolejka na Pico płynnie się opróżni)
                if (_isStreamPaused)
                {
                    TxtStreamProgress.Text = $"PAUZA: {i} / {linesToSend.Count} (ACK: {_ackedPackets})";
                    while (_isStreamPaused)
                        await Task.Delay(50, ct);
                }

                // Czekaj na wolny slot w oknie (zwalniany przez ACK z Pico)
                await _ackWindow.WaitAsync(ct);

                bool isLast = (i == linesToSend.Count - 1);
                string jsonPacket = JsonSerializer.Serialize(new
                {
                    t = 1,
                    g = linesToSend[i],
                    i = i + 1,
                    l = isLast
                });

                bool sent = await _ws.SendTextAsync(jsonPacket, ct);
                if (!sent)
                {
                    AppendLog($"[ERR] Zerwano wysyłanie na linii {i + 1}: {linesToSend[i]}");
                    break;
                }

                TxtStreamProgress.Text = $"TX: {i + 1}/{linesToSend.Count} | ACK: {_ackedPackets}";
            }

            // Czekaj na potwierdzenie ostatnich pakietów będących jeszcze w kolejce Pico
            while (!ct.IsCancellationRequested && _ackedPackets < linesToSend.Count)
            {
                TxtStreamProgress.Text = $"Kończenie: ACK {_ackedPackets} / {linesToSend.Count}";
                await Task.Delay(50, ct);
            }

            if (!ct.IsCancellationRequested)
            {
                TxtStreamProgress.Text = $"Gotowe: {linesToSend.Count} / {linesToSend.Count}";
                AppendLog("[TX] Program wykonany w całości.");
            }
        }
        catch (OperationCanceledException)
        {
            TxtStreamProgress.Text = "Przerwano";
            AppendLog("[SYS] Wysyłanie G-Code zostało przerwane.");
        }
        finally
        {
            _isStreaming = false;
            _isStreamPaused = false;
            _ackWindow?.Dispose();
            _ackWindow = null;
            BtnSendGCode.IsEnabled = true;
            BtnPauseStream.IsEnabled = false;
            UpdatePauseButtonVisual();
        }
    }
    private void OnPauseStreamClick(object sender, RoutedEventArgs e)
    {
        if (!_isStreaming)
            return;

        _isStreamPaused = !_isStreamPaused;
        UpdatePauseButtonVisual();
        AppendLog(_isStreamPaused
            ? "[SYS] PAUZA: wstrzymano wysyłanie kolejnych linii G-Code."
            : "[SYS] WZNOWIONO wysyłanie G-Code.");
    }

    private async void OnAbortClick(object sender, RoutedEventArgs e)
    {
        StopStreamingInternal();

        if (_ws.isConn)
        {
            await _ws.SendTextAsync("ABORT");
            AppendLog("[TX] ABORT");
        }
        else if (_api.Current is not null)
        {
            await _api.SendJogCommandAsync("ABORT");
            AppendLog("[HTTP] ABORT");
        }
    }

    private void StopStreamingInternal()
    {
        _isStreamPaused = false;
        _streamCts?.Cancel();
        UpdatePauseButtonVisual();
    }

    private void UpdatePauseButtonVisual()
    {
        if (_isStreamPaused)
        {
            BtnPauseStream.Content = "Wznów";
            BtnPauseStream.Background = new SolidColorBrush(Color.FromRgb(46, 125, 50));
            BtnPauseStream.BorderBrush = new SolidColorBrush(Color.FromRgb(27, 94, 32));
        }
        else
        {
            BtnPauseStream.Content = "Pauza";
            BtnPauseStream.Background = new SolidColorBrush(Color.FromRgb(245, 124, 0));
            BtnPauseStream.BorderBrush = new SolidColorBrush(Color.FromRgb(187, 77, 0));
        }
    }

    // =========================================================================
    // 4. STEROWANIE RĘCZNE (JOG) I KONSOLA RAW
    // =========================================================================

    private async Task SendJogAxisAsync(string axis, int direction)
    {
        if (_api.Current is null)
        {
            AppendLog("[SYS] Brak połączenia HTTP z nawijarką.");
            return;
        }

        string stepText = (CmbJogStep.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "1";
        if (!TryParseDouble(stepText, out double step) || step <= 0)
            return;

        if (!TryParseDouble(TxtJogSpeed.Text, out double speed) || speed <= 0)
            speed = 500;

        double target = (axis == "X" ? _liveX : _liveY) + (direction * step);
        string cmd = string.Create(CultureInfo.InvariantCulture, $"G1 {axis}{target:0.###} F{speed:0.##}");

        bool ok = await _api.SendJogCommandAsync(cmd);
        AppendLog(ok ? $"[JOG] {cmd}" : $"[JOG-ERR] Nie udało się wysłać: {cmd}");
    }

    private async Task SendHomeAsync()
    {
        if (_api.Current is null)
        {
            AppendLog("[SYS] Brak połączenia HTTP z nawijarką.");
            return;
        }

        bool ok = await _api.SendJogCommandAsync("HOME");
        if (ok)
        {
            _liveX = 0;
            _liveY = 0;
            if (_scene3D.IsLiveMode)
                _scene3D.UpdateLivePose(0, 0);
        }

        AppendLog(ok ? "[JOG] HOME (G28)" : "[JOG-ERR] Błąd bazowania HOME.");
    }

    private async Task SendRawCommandAsync()
    {
        string cmd = TxtRawCommand.Text.Trim();
        if (string.IsNullOrEmpty(cmd))
            return;

        if (!_ws.isConn)
        {
            AppendLog("[SYS] WebSocket nie jest połączony.");
            return;
        }

        bool ok = await _ws.SendTextAsync(cmd);
        AppendLog(ok ? $"[TX] {cmd}" : $"[TX-ERR] {cmd}");
        if (ok)
            TxtRawCommand.Clear();
    }

    // =========================================================================
    // 5. ZAKŁADKA KONFIGURACJI PICO (/api/config)
    // =========================================================================

    private async Task RefreshConfigFromPicoAsync()
    {
        if (_api.Current is null)
        {
            TxtConfigStatus.Text = "Brak połączenia z nawijarką.";
            return;
        }

        BtnConfigRefresh.IsEnabled = false;
        TxtConfigStatus.Text = "Pobieram konfigurację...";

        try
        {
            var cfg = await _api.RefreshConfigAsync();
            if (cfg is null)
            {
                TxtConfigStatus.Text = "Nie udało się pobrać /api/config.";
                return;
            }

            ApplyFirmwareConfigToUi(cfg);
            TxtConfigStatus.Text = "Konfiguracja pobrana z Pico.";
            AppendLog("[CFG] Pobrano aktualną konfigurację z Pico.");
        }
        finally
        {
            BtnConfigRefresh.IsEnabled = true;
        }
    }

    private async Task SaveConfigToPicoAsync()
    {
        if (_api.Current is null)
        {
            TxtConfigStatus.Text = "Brak połączenia z nawijarką.";
            return;
        }

        if (!TryParseDouble(CfgMaxSpeedX, out double maxSpeedX, positiveOnly: true) ||
            !TryParseDouble(CfgMaxSpeedY, out double maxSpeedY, positiveOnly: true) ||
            !TryParseDouble(CfgMaxZ, out double maxZ, positiveOnly: true) ||
            !TryParseDouble(CfgStepsMm, out double stepsMm, positiveOnly: true) ||
            !TryParseDouble(CfgStepsRot, out double stepsRot, positiveOnly: true) ||
            !TryParseInt(CfgMicroSteps, out int microSteps, positiveOnly: true) ||
            !TryParseDouble(CfgCurrX, out double currX, positiveOnly: true) ||
            !TryParseDouble(CfgCurrY, out double currY, positiveOnly: true) ||
            !TryParseInt(CfgRampSteps, out int rampSteps, positiveOnly: true) ||
            !TryParseInt(CfgChunkSize, out int chunkSize, positiveOnly: true) ||
            !TryParseDouble(CfgVMin, out double vMin, positiveOnly: true))
        {
            TxtConfigStatus.Text = "Popraw pola zaznaczone na czerwono.";
            return;
        }

        var diff = new Dictionary<string, object>();
        var prev = _lastFirmwareConfig;

        void AddIfChanged(string key, double value, double? oldVal)
        {
            if (oldVal is null || Math.Abs(value - oldVal.Value) > 1e-6)
                diff[key] = value;
        }

        void AddIntIfChanged(string key, int value, int? oldVal)
        {
            if (oldVal is null || value != oldVal.Value)
                diff[key] = value;
        }

        AddIfChanged("max_speed_x", maxSpeedX, prev?.MaxSpeedX);
        AddIfChanged("max_speed_y", maxSpeedY, prev?.MaxSpeedY);
        AddIfChanged("max_z", maxZ, prev?.MaxZ);
        AddIfChanged("steps_mm", stepsMm, prev?.stepsMm);
        AddIfChanged("steps_rot", stepsRot, prev?.stepsRot);
        AddIntIfChanged("micro_steps", microSteps, prev?.microSteps);
        AddIfChanged("curr_x", currX, prev?.currX);
        AddIfChanged("curr_y", currY, prev?.currY);
        AddIntIfChanged("ramp_steps", rampSteps, prev?.rampSteps);
        AddIntIfChanged("chunk_size", chunkSize, prev?.chunkSize);
        AddIfChanged("v_min", vMin, prev?.vMin);

        if (diff.Count == 0)
        {
            TxtConfigStatus.Text = "Brak zmian do wysłania.";
            return;
        }

        BtnConfigSave.IsEnabled = false;
        TxtConfigStatus.Text = $"Zapisuję ({diff.Count} pól)...";

        try
        {
            bool ok = await _api.UpdateConfigAsync(diff);
            if (!ok)
            {
                TxtConfigStatus.Text = "Błąd zapisu na Pico.";
                AppendLog("[CFG-ERR] POST /api/config zwrócił błąd.");
                return;
            }

            var refreshed = await _api.RefreshConfigAsync();
            if (refreshed is not null)
                ApplyFirmwareConfigToUi(refreshed);

            TxtConfigStatus.Text = "Zapisano w nawijarce.";
            AppendLog($"[CFG] Zapisano zmiany ({string.Join(", ", diff.Keys)}).");
        }
        finally
        {
            BtnConfigSave.IsEnabled = true;
        }
    }

    private void ApplyFirmwareConfigToUi(FirmwareConfigDto cfg)
    {
        _lastFirmwareConfig = cfg;

        CfgMaxSpeedX.Text = cfg.MaxSpeedX.ToString("0.###", CultureInfo.InvariantCulture);
        CfgMaxSpeedY.Text = cfg.MaxSpeedY.ToString("0.###", CultureInfo.InvariantCulture);
        CfgMaxZ.Text = cfg.MaxZ.ToString("0.###", CultureInfo.InvariantCulture);
        CfgStepsMm.Text = cfg.stepsMm.ToString("0.###", CultureInfo.InvariantCulture);
        CfgStepsRot.Text = cfg.stepsRot.ToString("0.###", CultureInfo.InvariantCulture);
        CfgMicroSteps.Text = cfg.microSteps.ToString(CultureInfo.InvariantCulture);
        CfgCurrX.Text = cfg.currX.ToString("0.###", CultureInfo.InvariantCulture);
        CfgCurrY.Text = cfg.currY.ToString("0.###", CultureInfo.InvariantCulture);
        CfgRampSteps.Text = cfg.rampSteps.ToString(CultureInfo.InvariantCulture);
        CfgChunkSize.Text = cfg.chunkSize.ToString(CultureInfo.InvariantCulture);
        CfgVMin.Text = cfg.vMin.ToString("0.####", CultureInfo.InvariantCulture);

        CfgBrakeMaxCurr.Text = cfg.MaxZ.ToString("0.###", CultureInfo.InvariantCulture);

        _machineConfig = cfg.ToMachineConfig();
        ScheduleRecalc();
    }

    // =========================================================================
    // 6. REAKTYWNY GENERATOR + SYMULATOR + ODŚWIEŻENIE 3D
    // =========================================================================

    private void UpdateDynamicPanels()
    {
        bool isRound = CmbBobbinType.SelectedIndex == 0;
        PanelRound.Visibility = isRound ? Visibility.Visible : Visibility.Collapsed;
        PanelSquare.Visibility = isRound ? Visibility.Collapsed : Visibility.Visible;

        bool isOrtho = CmbWindingMode.SelectedIndex == 0;
        PanelOrthocyclic.Visibility = isOrtho ? Visibility.Visible : Visibility.Collapsed;

        int targetIdx = CmbTargetType.SelectedIndex;
        PanelTargetFill.Visibility = targetIdx == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelTargetTurns.Visibility = targetIdx == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelTargetLayers.Visibility = targetIdx == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ScheduleRecalc()
    {
        _recalcTimer.Stop();
        _recalcTimer.Start();
    }

    private void RecalculatePlan()
    {
        TxtPlanError.Visibility = Visibility.Collapsed;
        TxtPlanError.Text = string.Empty;

        try
        {
            if (!TryBuildMachineConfig(out var machineCfg))
                throw new InvalidOperationException("Nieprawidłowe parametry kalibracji hamulca.");

            if (!TryBuildBobbin(out var bobbin))
                throw new InvalidOperationException("Popraw podświetlone wymiary karkasu.");

            if (!TryBuildWindingJob(out var job))
                throw new InvalidOperationException("Popraw podświetlone parametry drutu lub nawijania.");

            var plan = _planner.Plan(bobbin, job, machineCfg);
            var gcode = _gcodeGenerator.Generate(bobbin, job, machineCfg, plan);

            // Symulacja G-Code i aktualizacja sceny 3D
            var limits = SimMachineLimits.FromMachineConfig(machineCfg);
            var simResult = _simulator.Simulate(gcode, limits);
            var profile3D = BuildBobbinProfile3D(bobbin, job.Wire.OuterDiameterMm);

            _currentPlan = plan;
            _currentGCode = gcode;

            _scene3D.LoadSimulation(bobbin, job, simResult, profile3D);
            if (_scene3D.IsLiveMode)
                _scene3D.UpdateLivePose(_liveX, _liveY);

            // Podsumowanie
            BannerOverflow.Visibility = plan.ExceedsBobbinHeight ? Visibility.Visible : Visibility.Collapsed;
            TxtCalcTotalTurns.Text = plan.TotalTurns.ToString(CultureInfo.InvariantCulture);
            TxtCalcTotalLayers.Text = plan.TotalLayers.ToString(CultureInfo.InvariantCulture);
            TxtCalcWireLength.Text = $"{plan.TotalWireLength / 1000.0:0.00} m";
            TxtCalcBuildHeight.Text = $"{plan.FinalBuildHeight:0.00} mm";
            TxtCalcResistanceDc.Text = $"{plan.Electrical.ResistanceDc:0.000} Ω";
            TxtCalcInductance.Text = $"{plan.Electrical.Inductance:0.0} µH";
            TxtCalcFillFactor.Text = $"{plan.Electrical.CopperFillFactor * 100.0:0.0} %";
            TxtCalcCopperMass.Text = $"{plan.Electrical.CopperMassGrams:0.00} g";
            TxtCalcTimeConstant.Text = $"{plan.Electrical.TimeConstant:0.00} µs";
            TxtCalcFluxArea.Text = $"{plan.Electrical.FluxAreaTurnsM2:0.0000} m²";
            TxtCalcHarvesterPF.Text = $"{plan.Electrical.HarvesterPowerFactor:0.000000}";

            // Tabela warstw + podgląd G-Code
            GridLayers.ItemsSource = plan.Layers;
            TxtGCode.Text = string.Join(Environment.NewLine, gcode);

            if (!_isStreaming)
                BtnSendGCode.IsEnabled = gcode.Count > 0;
        }
        catch (Exception ex)
        {
            _currentPlan = null;
            _currentGCode = new List<string>();
            GridLayers.ItemsSource = null;
            TxtGCode.Text = string.Empty;
            BannerOverflow.Visibility = Visibility.Collapsed;

            TxtPlanError.Text = ex.Message;
            TxtPlanError.Visibility = Visibility.Visible;

            if (!_isStreaming)
                BtnSendGCode.IsEnabled = false;
        }
    }

    private static BobbinProfile3D BuildBobbinProfile3D(IBobbinGeometry bobbin, double wireOuterDiameterMm)
    {
        if (bobbin is SquareBobbin sb)
        {
            return new BobbinProfile3D(
                IsSquare: true,
                CoreWidthMm: sb.CoreWidth,
                CoreHeightMm: sb.CoreHeight,
                CornerRadiusMm: sb.CornerRadius,
                WireOuterDiameterMm: wireOuterDiameterMm
            );
        }

        double coreD = bobbin is RoundBobbin rb ? rb.CoreDiameter : 20.0;
        return new BobbinProfile3D(
            IsSquare: false,
            CoreWidthMm: coreD,
            CoreHeightMm: coreD,
            CornerRadiusMm: 0.0,
            WireOuterDiameterMm: wireOuterDiameterMm
        );
    }

    private bool TryBuildMachineConfig(out MachineConfig config)
    {
        config = _machineConfig;

        bool ok =
            TryParseDouble(CfgBrakeCoeffA, out double a, positiveOnly: false) &
            TryParseDouble(CfgBrakeCoeffB, out double b, positiveOnly: false) &
            TryParseDouble(CfgBrakeCoeffC, out double c, positiveOnly: false) &
            TryParseDouble(CfgBrakeMinCurr, out double minMa, positiveOnly: false) &
            TryParseDouble(CfgBrakeMaxCurr, out double maxMa, positiveOnly: true);

        if (!ok || maxMa < minMa)
            return false;

        config = _machineConfig with
        {
            Brake = new BrakeProfile
            {
                CoeffA = a,
                CoeffB = b,
                CoeffC = c,
                MinCurrentMa = minMa,
                MaxCurrentMa = maxMa
            }
        };
        return true;
    }

    private bool TryBuildBobbin(out IBobbinGeometry bobbin)
    {
        bobbin = null!;

        bool commonOk =
            TryParseDouble(TxtWindowWidth, out double windowW, positiveOnly: true) &
            TryParseDouble(TxtFlangeThickness, out double flangeT, positiveOnly: false);

        if (CmbBobbinType.SelectedIndex == 0)
        {
            bool roundOk =
                TryParseDouble(TxtRoundCoreDiameter, out double coreD, positiveOnly: true) &
                TryParseDouble(TxtRoundFlangeDiameter, out double flangeD, positiveOnly: true);

            if (!commonOk || !roundOk)
                return false;

            bobbin = new RoundBobbin(coreD, flangeD, windowW, flangeT);
            return true;
        }
        else
        {
            bool sqOk =
                TryParseDouble(TxtSquareCoreWidth, out double coreW, positiveOnly: true) &
                TryParseDouble(TxtSquareCoreHeight, out double coreH, positiveOnly: true) &
                TryParseDouble(TxtSquareMaxBuildHeight, out double maxH, positiveOnly: true) &
                TryParseDouble(TxtSquareCornerRadius, out double cornerR, positiveOnly: false);

            if (!commonOk || !sqOk)
                return false;

            bobbin = new SquareBobbin(coreW, coreH, windowW, maxH, cornerR, flangeT);
            return true;
        }
    }

    private bool TryBuildWindingJob(out WindingJob job)
    {
        job = null!;

        bool wireOk =
            TryParseDouble(TxtWireBareDiameter, out double bareD, positiveOnly: true) &
            TryParseDouble(TxtWireOuterDiameter, out double outerD, positiveOnly: true) &
            TryParseDouble(TxtPackingTolerance, out double packing, positiveOnly: true) &
            TryParseDouble(TxtTargetStressMPa, out double stress, positiveOnly: true) &
            TryParseDouble(TxtResistivity, out double resistivity, positiveOnly: true);

        bool motionOk =
            TryParseDouble(TxtTargetLinearSpeed, out double linSpeed, positiveOnly: true) &
            TryParseDouble(TxtMaxSpindleRpm, out double maxRpm, positiveOnly: true) &
            TryParseDouble(TxtStartOffsetMm, out double startOffset, positiveOnly: false) &
            TryParseDouble(TxtBacklashXMm, out double backlash, positiveOnly: false) &
            TryParseDouble(TxtTensionTaperFactor, out double taper, positiveOnly: false) &
            TryParseDouble(TxtCrossoverAngleDeg, out double crossoverDeg, positiveOnly: true) &
            TryParseInt(TxtSegmentsPerTurnSquare, out int segSquare, positiveOnly: true);

        bool optionalOk =
            TryParseNullableDouble(TxtActiveZoneWidthMm, out double? activeZone, positiveOnly: true) &
            TryParseNullableDouble(TxtTensionOverrideGrams, out double? tensionOverride, positiveOnly: true);

        var targetType = CmbTargetType.SelectedIndex switch
        {
            1 => WindingTargetType.ByTurns,
            2 => WindingTargetType.ByLayers,
            _ => WindingTargetType.FillBobbin
        };

        double fillFactor = 0.90;
        int? targetTurns = null;
        int? targetLayers = null;
        bool targetOk = true;

        if (targetType == WindingTargetType.FillBobbin)
        {
            targetOk = TryParseDouble(TxtBobbinFillFactor, out fillFactor, positiveOnly: true) && fillFactor <= 1.0;
            if (!targetOk) TxtBobbinFillFactor.BorderBrush = Brushes.Red;
        }
        else if (targetType == WindingTargetType.ByTurns)
        {
            targetOk = TryParseInt(TxtTargetTurns, out int t, positiveOnly: true);
            targetTurns = t;
        }
        else
        {
            targetOk = TryParseInt(TxtTargetLayers, out int l, positiveOnly: true);
            targetLayers = l;
        }

        if (!wireOk || !motionOk || !optionalOk || !targetOk)
            return false;

        if (outerD < bareD)
        {
            TxtWireOuterDiameter.BorderBrush = Brushes.Red;
            throw new InvalidOperationException("Średnica z emalią nie może być mniejsza niż średnica samej miedzi.");
        }

        var wire = new WireSpec
        {
            BareDiameterMm = bareD,
            OuterDiameterMm = outerD,
            PackingTolerance = packing,
            TargetStressMPa = stress,
            ResistivityOhmMm2PerM = resistivity
        };

        job = new WindingJob
        {
            Wire = wire,
            Mode = CmbWindingMode.SelectedIndex == 0 ? WindingMode.Orthocyclic : WindingMode.Helical,
            TargetType = targetType,
            Alignment = CmbAlignment.SelectedIndex switch
            {
                1 => WindingAlignment.Center,
                2 => WindingAlignment.Right,
                _ => WindingAlignment.Left
            },
            ActiveZoneWidthMm = activeZone,
            TargetTurns = targetTurns,
            TargetLayers = targetLayers,
            BobbinFillFactor = fillFactor,
            TensionOverrideGrams = tensionOverride,
            TensionTaperFactor = taper,
            StartOffsetMm = startOffset,
            TargetLinearSpeedMmPerSec = linSpeed,
            MaxSpindleRpm = maxRpm,
            BacklashXMm = backlash,
            CrossoverAngleDeg = crossoverDeg,
            SegmentsPerTurnSquare = segSquare
        };

        return true;
    }

    // =========================================================================
    // 7. POMOCNICZE PARSERY I LOGOWANIE
    // =========================================================================

    private static string FormatTime(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1.0 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    private static bool TryParseDouble(string text, out double value)
    {
        string normalized = text.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && !double.IsNaN(value) && !double.IsInfinity(value);
    }

    private static bool TryParseDouble(TextBox tb, out double value, bool positiveOnly)
    {
        bool ok = TryParseDouble(tb.Text, out value) && (positiveOnly ? value > 0 : value >= 0);
        if (ok) tb.ClearValue(BorderBrushProperty);
        else tb.BorderBrush = Brushes.Red;
        return ok;
    }

    private static bool TryParseNullableDouble(TextBox tb, out double? value, bool positiveOnly)
    {
        if (string.IsNullOrWhiteSpace(tb.Text))
        {
            value = null;
            tb.ClearValue(BorderBrushProperty);
            return true;
        }

        if (TryParseDouble(tb, out double parsed, positiveOnly))
        {
            value = parsed;
            return true;
        }

        value = null;
        return false;
    }

    private static bool TryParseInt(TextBox tb, out int value, bool positiveOnly)
    {
        bool ok = int.TryParse(tb.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
            && (positiveOnly ? value > 0 : value >= 0);
        if (ok) tb.ClearValue(BorderBrushProperty);
        else tb.BorderBrush = Brushes.Red;
        return ok;
    }

    private static bool TryGetDouble(JsonElement root, out double value, params string[] names)
    {
        foreach (string name in names)
        {
            if (root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out value))
                return true;
        }
        value = 0;
        return false;
    }

    private static bool TryGetInt(JsonElement root, out int value, params string[] names)
    {
        foreach (string name in names)
        {
            if (root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out value))
                return true;
        }
        value = 0;
        return false;
    }

    private static bool TryGetString(JsonElement root, out string? value, params string[] names)
    {
        foreach (string name in names)
        {
            if (root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                value = prop.GetString();
                return true;
            }
        }
        value = null;
        return false;
    }

    private void SetStatus(string text, Brush color)
    {
        TxtStatus.Text = text;
        TxtStatus.Foreground = color;
    }

    private void AppendLog(string line)
    {
        if (TxtLog.Text.Length > 30_000)
            TxtLog.Text = TxtLog.Text[^15_000..];

        TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
        TxtLog.ScrollToEnd();
    }

    protected override void OnClosed(EventArgs e)
    {
        _recalcTimer.Stop();
        _scene3D.Dispose();
        _streamCts?.Cancel();
        _streamCts?.Dispose();
        _ws.Dispose();
        (_api as IDisposable)?.Dispose();
        base.OnClosed(e);
    }
}