using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static System.FormattableString;
using P = Service.LedPipeline;

namespace Service
{
    // Drives a WLED controller (https://kno.wled.ge) with the screen edge colors.
    //
    // The TV does everything the ESP32 firmware used to: the LED layout (LightSettings), the
    // color pipeline (LedPipeline: smoothing, saturation, scene cuts, white balance, gamma, dark
    // threshold), brightness, the static color of plain mode, the identify blink and the
    // calibration preview. WLED only displays the result: finished RGB per LED, in strip order,
    // over DDP (UDP port 4048, https://kno.wled.ge/interfaces/ddp/).
    //
    // Threads: Offer() (capture thread) drops the newest frame in a mailbox; the "Wled" thread
    // runs the pipeline every TickMs, sends a DDP frame when the output changed (and at least
    // every KeepAliveMs, so WLED stays in realtime mode), and applies configured WLED power
    // actions when the output stays dark or the TV enters standby. Settings, identify and preview
    // come from the main thread through volatile fields.
    sealed class WledOutput : IDisposable
    {
        public const int DdpPort = 4048;
        public const int TickMs = 20;
        public const int KeepAliveMs = 1000;
        public const int AutoOffTimeoutMs = 5000;    // no frames this long: fade to dark
        public const int IdentifyBlinks = 3;
        public const int IdentifyDurationMs = 2000;
        public const int PreviewMs = 10_000;
        private const int DdpMaxDataBytes = 1440;    // 480 RGB pixels per packet
        private const int DarkSettledMs = 1500;      // fully dark this long: switch WLED off
        private const int TvPowerPollMs = 1000;
        private const int TvPowerStateMaxAgeMs = 3000;
        private const int TvOffActionDelayMs = 500;

        private readonly WledFinder _finder;
        private readonly Action<string, string> _log;
        private readonly UdpClient _udp = new UdpClient();
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        private readonly Thread _thread;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private volatile LightSettings _settings;
        private volatile WledPowerAction _onTvOff;
        private volatile WledPowerAction _onTvBlank;
        private EdgeFrame _mailbox;                  // Interlocked.Exchange
        private long _identifyUntil;                 // _clock ms; 0 = none
        private long _identifyStart;
        private volatile LightSettings _preview;     // layout shown by the preview, null = none
        private long _previewUntil;

        // Output thread only.
        private P.LedState[] _state = Array.Empty<P.LedState>();
        private P.Rgb[] _target = Array.Empty<P.Rgb>();
        private byte[] _out = Array.Empty<byte>();
        private byte[] _sent = Array.Empty<byte>();
        private byte[] _packet = new byte[10 + DdpMaxDataBytes];
        private byte _seq;
        private byte _prevAvgLuma;
        private bool _fadeIn = true;
        private bool _autoOff = true;
        private long _lastFrameAt = -AutoOffTimeoutMs;
        private long _lastSendAt = -KeepAliveMs;
        private long _lastTick;
        private long _darkSince = -1;
        private volatile bool _darkActionDone;
        private bool _lastFirstSegment;
        private bool _havePowerScope;
        private volatile int _wledOn = -1;           // 0 = off, 1 = on, -1 = unknown
        private volatile string _powerStateHost;
        private volatile WledPowerState _previousPowerState;
        private int _powerStateReadInProgress;
        private int _powerStateGeneration;
        private long _nextPowerStateRead;
        private volatile bool _needsPowerStateSnapshot;
        private bool _tvOffActionPending;
        private volatile bool _wledPowerCycleInProgress;
        private int _lastHandledTvPowerState = (int)TvPowerStatus.Unknown;
        private long _tvStandbySince = -1;
        private byte[] _standbyFadeFrom;
        private bool _tvStandbyFadeComplete;
        private volatile int _tvPowerState = (int)TvPowerStatus.Unknown;
        private long _tvPowerStateAt = -1;
        private volatile string _tvPowerError;
        private int _tvPowerReadInProgress;
        private long _nextTvPowerRead;
        private long _nextTvPowerErrorLog;
        private volatile bool _tvOffActionDone;
        private LightSettings _lutFor;
        private P.OutputLut _lut;
        private volatile string _sentTo;

        // Status / metrics.
        private long _framesIn;
        private long _framesSent;
        private int _failures;
        private volatile string _lastError;
        private long _lastFrameInAt = -1;
        private volatile int _configRev = new Random().Next(1, int.MaxValue / 2);

        public WledOutput(WledFinder finder, LightSettings settings, WledPowerAction onTvOff, WledPowerAction onTvBlank, Action<string, string> log)
        {
            _finder = finder;
            _settings = settings;
            _onTvOff = onTvOff;
            _onTvBlank = onTvBlank;
            _log = log;
            _thread = new Thread(Loop) { IsBackground = true, Name = "Wled" };
        }

        public void Start() => _thread.Start();

        public LightSettings Settings => _settings;
        public int ConfigRev => _configRev;

        // Main thread: new settings take effect on the next tick.
        public void SetSettings(LightSettings s)
        {
            _settings = s;
            Interlocked.Increment(ref _configRev);
        }

        public void SetPowerActions(WledPowerAction onTvOff, WledPowerAction onTvBlank)
        {
            _onTvOff = onTvOff;
            _onTvBlank = onTvBlank;
        }

        public void Identify()
        {
            long now = _clock.ElapsedMilliseconds;
            Interlocked.Exchange(ref _identifyStart, now);
            Interlocked.Exchange(ref _identifyUntil, now + IdentifyDurationMs);
        }

        public void Preview(LightSettings layout)
        {
            _preview = layout;
            Interlocked.Exchange(ref _previewUntil, _clock.ElapsedMilliseconds + PreviewMs);
        }

        // Capture thread, never blocks.
        public void Offer(EdgeFrame frame)
        {
            Interlocked.Exchange(ref _mailbox, frame);
            Interlocked.Increment(ref _framesIn);
            Interlocked.Exchange(ref _lastFrameInAt, _clock.ElapsedMilliseconds);
        }

        // ------------------------------------------------------------------ loop

        private void Loop()
        {
            _lastTick = _clock.ElapsedMilliseconds;
            while (!_stop.IsCancellationRequested)
            {
                try { Tick(); }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    if (Interlocked.Increment(ref _failures) % 30 == 1) _log("WledError", ex.ToString());
                }
                _stop.Token.WaitHandle.WaitOne(TickMs);
            }
        }

        private void Tick()
        {
            long now = _clock.ElapsedMilliseconds;
            int dt = (int)Math.Max(1, now - _lastTick);
            _lastTick = now;
            var s = _settings;
            string host = _finder.Host;

            // A new frame is always taken from the mailbox, so the target stays current.
            var frame = Interlocked.Exchange(ref _mailbox, null);

            bool identifying = now < Interlocked.Read(ref _identifyUntil);
            var preview = now < Interlocked.Read(ref _previewUntil) ? _preview : null;
            if (preview == null && _preview != null) { _preview = null; ResetSmoothing(); }

            int n;
            bool dark;
            if (identifying)
            {
                // Every LED of the layout (and of a running preview): white, dark, white, …
                n = Math.Max(s.NumLeds, preview?.NumLeds ?? 0);
                Ensure(n);
                long elapsed = now - Interlocked.Read(ref _identifyStart);
                int slot = (int)(elapsed * (2 * IdentifyBlinks) / IdentifyDurationMs);
                byte v = slot % 2 == 0 ? (byte)255 : (byte)0;
                for (int i = 0; i < n * 3; i++) _out[i] = v;
                dark = false;
            }
            else if (preview != null)
            {
                n = preview.NumLeds;
                Ensure(n);
                DrawPreview(preview);
                dark = false;
            }
            else if (!s.Power)
            {
                n = s.NumLeds;
                Ensure(n);
                Array.Clear(_out, 0, n * 3);
                dark = true;
                ResetSmoothing();
            }
            else if (s.LedMode == 0)
            {
                n = s.NumLeds;
                Ensure(n);
                var c = Final(Lut(s), new P.Rgb(s.ColorR, s.ColorG, s.ColorB), s.Brightness, s.BrightnessBoost);
                for (int i = 0; i < n; i++) { _out[3 * i] = c.R; _out[3 * i + 1] = c.G; _out[3 * i + 2] = c.B; }
                dark = c.R == 0 && c.G == 0 && c.B == 0;
                ResetSmoothing();
            }
            else
            {
                n = s.NumLeds;
                Ensure(n);
                if (frame != null) ApplyFrame(frame, s, now);
                if (!_autoOff && now - _lastFrameAt > AutoOffTimeoutMs)
                {
                    // Frames stopped (TV standby, capture paused): fade out, fade the next one in.
                    _autoOff = true;
                    Array.Clear(_target, 0, n);
                    _prevAvgLuma = 0;
                    _fadeIn = true;
                    for (int i = 0; i < n; i++) { _state[i].Path = P.Path.Fade; _state[i].TR = _state[i].TG = _state[i].TB = 0; }
                }
                var lut = Lut(s);
                var a = P.ComputeAlphas(dt, s.SmoothingMs, s.Damping);
                dark = true;
                for (int i = 0; i < n; i++)
                {
                    if (s.SmoothingStyle == 1) P.SpringStep(ref _state[i], dt, a, s.Damping);
                    else P.Step(ref _state[i], _target[i], a);
                    var o = Final(lut, P.Shown(_state[i]), s.Brightness, s.BrightnessBoost);
                    _out[3 * i] = o.R; _out[3 * i + 1] = o.G; _out[3 * i + 2] = o.B;
                    if (o.R != 0 || o.G != 0 || o.B != 0) dark = false;
                }
            }

            ReadTvPowerState(now);
            int tvPowerState = CurrentTvPowerState(now);
            if (tvPowerState != (int)TvPowerStatus.Unknown && tvPowerState != _lastHandledTvPowerState)
            {
                int previousTvPowerState = _lastHandledTvPowerState;
                _lastHandledTvPowerState = tvPowerState;
                _tvStandbySince = tvPowerState == (int)TvPowerStatus.Standby ? now : -1;
                _standbyFadeFrom = null;
                _tvStandbyFadeComplete = false;
                _darkSince = -1;
                _darkActionDone = false;
                if (ShouldCaptureWledPowerState(
                    (TvPowerStatus)previousTvPowerState, (TvPowerStatus)tvPowerState))
                {
                    Interlocked.Increment(ref _powerStateGeneration);
                    _previousPowerState = null;
                    _powerStateHost = null;
                    _nextPowerStateRead = 0;
                    _needsPowerStateSnapshot = true;
                    _tvOffActionPending = false;
                    _tvOffActionDone = false;
                }
                else
                {
                    _tvOffActionPending = ShouldApplyTvOffAction(
                        (TvPowerStatus)previousTvPowerState, (TvPowerStatus)tvPowerState);
                    _tvOffActionDone = false;
                }
            }

            if (host == null) return;
            if (host != _sentTo)
            {
                _sentTo = host;
                _wledOn = -1;
                _sent = Array.Empty<byte>();
                _powerStateHost = null;
                _previousPowerState = null;
                Interlocked.Increment(ref _powerStateGeneration);
                _nextPowerStateRead = 0;
                _darkActionDone = false;
                _tvOffActionDone = false;
                _tvOffActionPending = false;
                _needsPowerStateSnapshot = tvPowerState == (int)TvPowerStatus.On;
                _havePowerScope = false;
            }
            if (!_havePowerScope || _lastFirstSegment != s.WledFirstSegment)
            {
                if (_havePowerScope)
                {
                    _wledOn = -1;
                    _tvOffActionDone = false;
                }
                _lastFirstSegment = s.WledFirstSegment;
                _havePowerScope = true;
            }
            if (_needsPowerStateSnapshot || _tvOffActionPending)
                ReadPreviousPowerState(host, now);

            // The setting only changes what is switched on and off: the controller or segment 0.
            bool firstSeg = s.WledFirstSegment;
            bool tvInStandby = tvPowerState == (int)TvPowerStatus.Standby
                || tvPowerState == (int)TvPowerStatus.Unknown
                    && _lastHandledTvPowerState == (int)TvPowerStatus.Standby;
            if (tvInStandby)
            {
                _darkSince = -1;
                _darkActionDone = false;
                if (_wledPowerCycleInProgress) return;
                if (!_tvStandbyFadeComplete)
                {
                    if (_standbyFadeFrom == null) _standbyFadeFrom = (byte[])_out.Clone();
                    long elapsed = Math.Max(0, now - _tvStandbySince);
                    ApplyStandbyFade(_out, _standbyFadeFrom, elapsed);
                    Send(host, n, now);
                    _sent = Array.Empty<byte>();
                    if (ShouldContinueStandbyFade(_tvStandbySince, now)) return;
                    _tvStandbyFadeComplete = true;
                }
                if (_tvOffActionPending && !_tvOffActionDone)
                    _tvOffActionDone = ApplyPowerAction(host, _onTvOff, firstSeg);
                return;
            }
            if (_wledPowerCycleInProgress) return;

            // Only a confirmed-awake TV can trigger Blank. Unknown/stale power state must not
            // turn a standby transition into a blank action.
            if (dark)
            {
                if (tvPowerState != (int)TvPowerStatus.On)
                {
                    _darkSince = -1;
                    _darkActionDone = false;
                    Send(host, n, now);
                    return;
                }
                if (_darkSince < 0) _darkSince = now;
                long onConfirmedAt = Interlocked.Read(ref _tvPowerStateAt);
                if (onConfirmedAt < _darkSince || now - _darkSince < DarkSettledMs) Send(host, n, now);
                else
                {
                    if (!_darkActionDone)
                    {
                        Send(host, n, now, force: true);
                        _darkActionDone = ApplyPowerAction(host, _onTvBlank, firstSeg);
                        _sent = Array.Empty<byte>();
                    }
                }
                return;
            }
            _darkSince = -1;
            _darkActionDone = false;
            if (_previousPowerState == null)
            {
                Send(host, n, now);
                return;
            }
            if (_wledOn != 1) SetWledOn(host, true, firstSeg);
            Send(host, n, now);
        }

        private int CurrentTvPowerState(long now)
        {
            long updatedAt = Interlocked.Read(ref _tvPowerStateAt);
            if (updatedAt < 0 || now - updatedAt > TvPowerStateMaxAgeMs)
                return (int)TvPowerStatus.Unknown;
            return _tvPowerState;
        }

        private void ReadTvPowerState(long now)
        {
            if (now < _nextTvPowerRead || Interlocked.CompareExchange(ref _tvPowerReadInProgress, 1, 0) != 0)
                return;
            _nextTvPowerRead = now + TvPowerPollMs;
            Task.Run(async () =>
            {
                try
                {
                    var result = await FetchTvPowerState(_stop.Token).ConfigureAwait(false);
                    if (result.State == TvPowerStatus.Unknown)
                    {
                        _tvPowerError = result.Error ?? "TV power state is unavailable";
                        long errorAt = _clock.ElapsedMilliseconds;
                        if (errorAt >= _nextTvPowerErrorLog)
                        {
                            _nextTvPowerErrorLog = errorAt + 30_000;
                            _log("TvPowerStateError", _tvPowerError);
                        }
                        return;
                    }

                    int previous = _tvPowerState;
                    _tvPowerState = (int)result.State;
                    Interlocked.Exchange(ref _tvPowerStateAt, _clock.ElapsedMilliseconds);
                    _tvPowerError = null;
                    if (previous != (int)result.State)
                        _log("TvPowerState", $"{result.Host}: {result.State.ToString().ToLowerInvariant()}");
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    _tvPowerError = $"TV power state read failed: {ex.Message}";
                    long errorAt = _clock.ElapsedMilliseconds;
                    if (errorAt >= _nextTvPowerErrorLog)
                    {
                        _nextTvPowerErrorLog = errorAt + 30_000;
                        _log("TvPowerStateError", _tvPowerError);
                    }
                }
                finally { Interlocked.Exchange(ref _tvPowerReadInProgress, 0); }
            });
        }

        private async Task<TvPowerReadResult> FetchTvPowerState(CancellationToken token)
        {
            var hosts = TvPowerApiHosts();
            using var queryStop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pending = new List<Task<TvPowerReadResult>>();
            foreach (string host in hosts)
                pending.Add(ReadTvPowerStateFromHost(host, queryStop.Token));

            var errors = new List<string>();
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(completed);
                var result = await completed.ConfigureAwait(false);
                if (result.State != TvPowerStatus.Unknown)
                {
                    queryStop.Cancel();
                    return result;
                }
                if (!string.IsNullOrEmpty(result.Error)) errors.Add(result.Error);
            }
            return new TvPowerReadResult(TvPowerStatus.Unknown, null,
                errors.Count == 0 ? "No TV network address is available" : string.Join("; ", errors));
        }

        private async Task<TvPowerReadResult> ReadTvPowerStateFromHost(string host, CancellationToken token)
        {
            try
            {
                using var response = await _http.GetAsync($"http://{host}:8001/api/v2/", token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return new TvPowerReadResult(TvPowerStatus.Unknown, host, $"HTTP {(int)response.StatusCode}");
                string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return new TvPowerReadResult(ParseTvPowerStatus(json), host, null);
            }
            catch (OperationCanceledException) { return new TvPowerReadResult(TvPowerStatus.Unknown, host, null); }
            catch (Exception ex) { return new TvPowerReadResult(TvPowerStatus.Unknown, host, ex.Message); }
        }

        private static string[] TvPowerApiHosts()
        {
            var hosts = new List<string>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    var ip = address.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip)) continue;
                    var bytes = ip.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254) continue;
                    string host = ip.ToString();
                    if (!hosts.Contains(host)) hosts.Add(host);
                }
            }
            if (!hosts.Contains("127.0.0.1")) hosts.Add("127.0.0.1");
            return hosts.ToArray();
        }

        public enum TvPowerStatus
        {
            Unknown = -1,
            Standby = 0,
            On = 1
        }

        public static bool ShouldCaptureWledPowerState(TvPowerStatus previous, TvPowerStatus current) =>
            current == TvPowerStatus.On && previous != TvPowerStatus.On;

        public static bool ShouldApplyTvOffAction(TvPowerStatus previous, TvPowerStatus current) =>
            previous == TvPowerStatus.On && current == TvPowerStatus.Standby;

        internal static bool ShouldContinueStandbyFade(long standbySince, long now) =>
            standbySince >= 0 && now - standbySince < TvOffActionDelayMs;

        internal static void ApplyStandbyFade(byte[] output, byte[] start, long elapsed)
        {
            double remaining = Math.Max(0, TvOffActionDelayMs - Math.Max(0, elapsed))
                / (double)TvOffActionDelayMs;
            for (int i = 0; i < output.Length; i++)
                output[i] = i < start.Length ? (byte)(start[i] * remaining + 0.5) : (byte)0;
        }

        internal static bool ShouldCycleWledPowerForRestore(WledPowerAction action, WledPowerState state, bool firstSegment) =>
            action == WledPowerAction.Restore && (firstSegment ? state.On && state.Segment0On : state.On);

        private sealed class TvPowerReadResult
        {
            public readonly TvPowerStatus State;
            public readonly string Host;
            public readonly string Error;

            public TvPowerReadResult(TvPowerStatus state, string host, string error)
            {
                State = state;
                Host = host;
                Error = error;
            }
        }

        public static TvPowerStatus ParseTvPowerStatus(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("device", out var device) || device.ValueKind != JsonValueKind.Object
                || !device.TryGetProperty("PowerState", out var powerState) || powerState.ValueKind != JsonValueKind.String)
                throw new JsonException("TV API response must contain device.PowerState");

            string value = powerState.GetString();
            if (string.Equals(value, "on", StringComparison.OrdinalIgnoreCase)) return TvPowerStatus.On;
            if (string.Equals(value, "standby", StringComparison.OrdinalIgnoreCase)) return TvPowerStatus.Standby;
            throw new JsonException($"Unsupported TV PowerState: {value}");
        }

        private void ReadPreviousPowerState(string host, long now)
        {
            if (_powerStateHost == host || now < _nextPowerStateRead
                || Interlocked.CompareExchange(ref _powerStateReadInProgress, 1, 0) != 0) return;
            _nextPowerStateRead = now + KeepAliveMs * 5;
            int generation = Interlocked.CompareExchange(ref _powerStateGeneration, 0, 0);
            Task.Run(async () =>
            {
                try
                {
                    using var res = await _http.GetAsync($"http://{host}/json/state", _stop.Token).ConfigureAwait(false);
                    if (!res.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)res.StatusCode}");
                    string json = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var state = ParsePowerState(json);
                    if (host != _sentTo || generation != Interlocked.CompareExchange(ref _powerStateGeneration, 0, 0)) return;
                    _previousPowerState = state;
                    _powerStateHost = host;
                    _wledOn = (_settings.WledFirstSegment ? state.On && state.Segment0On : state.On) ? 1 : 0;
                    _needsPowerStateSnapshot = false;
                    _lastError = null;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    if (host == _sentTo)
                    {
                        _lastError = $"{host}: cannot read WLED power state: {ex.Message}";
                        _log("WledPowerStateError", _lastError);
                    }
                }
                finally { Interlocked.Exchange(ref _powerStateReadInProgress, 0); }
            });
        }

        private bool ApplyPowerAction(string host, WledPowerAction action, bool firstSegment)
        {
            var previousState = _previousPowerState;
            if (previousState == null) return false;
            if (action == WledPowerAction.Off)
            {
                if (_wledOn != 0) SetWledOn(host, false, firstSegment);
                return true;
            }
            if (ShouldCycleWledPowerForRestore(action, previousState, firstSegment))
            {
                CycleWledPowerAfterRealtimeStop(host, previousState, firstSegment);
                return true;
            }
            SetWledState(host, previousState, firstSegment);
            return true;
        }

        private void CycleWledPowerAfterRealtimeStop(string host, WledPowerState state, bool firstSegment)
        {
            _wledOn = 1;
            _wledPowerCycleInProgress = true;
            Task.Run(async () =>
            {
                try
                {
                    await PostPowerBodyAsync(host, PowerBody(false, firstSegment)).ConfigureAwait(false);
                    await PostPowerBodyAsync(host, RestoreBody(state, firstSegment)).ConfigureAwait(false);
                    _lastError = null;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    _lastError = $"{host}: power cycle: {ex.Message}";
                    await Task.Delay(KeepAliveMs).ConfigureAwait(false);
                    _wledOn = -1;
                    _darkActionDone = false;
                    _tvOffActionDone = false;
                }
                catch (OperationCanceledException) { }
                finally { _wledPowerCycleInProgress = false; }
            });
        }

        private void ApplyFrame(EdgeFrame frame, LightSettings s, long now)
        {
            int h = frame.H, v = frame.V, count = 2 * (h + v);
            var raw = new P.Rgb[count];
            for (int i = 0; i < count; i++) raw[i] = new P.Rgb(frame.Rgb[3 * i], frame.Rgb[3 * i + 1], frame.Rgb[3 * i + 2]);

            byte avg = P.AverageLuma(raw, count);
            bool cut = P.SceneCut(_prevAvgLuma, avg);
            _prevAvgLuma = avg;

            var ring = new P.Rgb[count];
            P.RingSmooth(raw, ring, count);
            int sat = P.SaturationQ8(s.Saturation);
            for (int i = 0; i < count; i++) ring[i] = P.Saturate(ring[i], sat);

            var sides = new P.Rgb[4][];
            int[] counts = { s.LedTop, s.LedRight, s.LedBottom, s.LedLeft };
            int[] srcOffset = { 0, h, h + v, 2 * h + v };
            int[] srcCount = { h, v, h, v };
            for (int side = 0; side < 4; side++)
            {
                sides[side] = new P.Rgb[counts[side]];
                P.InterpolateSide(ring, srcOffset[side], srcCount[side], sides[side], counts[side]);
            }
            int n = s.NumLeds;
            P.ForEach(s.StartCorner, s.Clockwise, counts, (idx, side, i) => { if (idx < n) _target[idx] = sides[side][i]; });

            var lut = Lut(s);
            for (int i = 0; i < n; i++)
            {
                var t = _target[i];
                P.OnFrame(ref _state[i], t, cut, _fadeIn);
                var sent = Final(lut, t, s.Brightness, s.BrightnessBoost);
                P.DarkThresholdAt(ref _state[i], ref t, Math.Max(sent.R, Math.Max(sent.G, sent.B)), s.DarkThreshold);
                _target[i] = t;
                if (_fadeIn) { _state[i].TR = t.R; _state[i].TG = t.G; _state[i].TB = t.B; }
                else P.SpringFrame(ref _state[i], t);
            }
            _lastFrameAt = now;
            _autoOff = false;
            _fadeIn = false;
        }

        // Each side its own color (top red, right green, bottom yellow, left blue), LED 0 white:
        // shows where the strip starts and which way it runs. Not dimmed or color corrected.
        private void DrawPreview(LightSettings p)
        {
            var colors = new[] { new P.Rgb(255, 0, 0), new P.Rgb(0, 255, 0), new P.Rgb(255, 255, 0), new P.Rgb(0, 0, 255) };
            int[] counts = { p.LedTop, p.LedRight, p.LedBottom, p.LedLeft };
            int n = p.NumLeds;
            P.ForEach(p.StartCorner, p.Clockwise, counts, (idx, side, i) =>
            {
                if (idx >= n) return;
                var c = idx == 0 ? new P.Rgb(255, 255, 255) : colors[side];
                _out[3 * idx] = c.R; _out[3 * idx + 1] = c.G; _out[3 * idx + 2] = c.B;
            });
        }

        private P.OutputLut Lut(LightSettings s)
        {
            if (!ReferenceEquals(s, _lutFor))
            {
                if (_lut == null || _lutFor == null || _lutFor.Gamma != s.Gamma || _lutFor.WbR != s.WbR || _lutFor.WbG != s.WbG || _lutFor.WbB != s.WbB)
                    _lut = new P.OutputLut(s.Gamma, s.WbR, s.WbG, s.WbB);
                _lutFor = s;
            }
            return _lut;
        }

        // What is sent for color c: white balance and gamma (unrounded), × brightness × boost,
        // rounded once. A color that would clip is scaled to its brightest channel (keeps its hue).
        public static P.Rgb Final(P.OutputLut lut, P.Rgb c, int brightness, float boost)
        {
            float f = brightness / 255f * Math.Max(1f, boost);
            float r = lut.RF[c.R] * f, g = lut.GF[c.G] * f, b = lut.BF[c.B] * f;
            float max = Math.Max(r, Math.Max(g, b));
            if (max > 255f) { float k = 255f / max; r *= k; g *= k; b *= k; }
            return new P.Rgb((byte)Math.Min(255, (int)(r + 0.5f)), (byte)Math.Min(255, (int)(g + 0.5f)), (byte)Math.Min(255, (int)(b + 0.5f)));
        }

        // Brightness (0–255) × boost (1–10). A color that would clip is scaled to its brightest
        // channel instead, so boosted colors keep their hue rather than washing out to white.
        public static P.Rgb Scale(P.Rgb c, int brightness, float boost = 1f)
        {
            float f = brightness / 255f * Math.Max(1f, boost);
            if (f >= 0.999f && f <= 1.001f) return c;
            int max = Math.Max(c.R, Math.Max(c.G, c.B));
            if (max == 0) return c;
            if (max * f > 255f) f = 255f / max;
            return new P.Rgb((byte)Math.Min(255, (int)(c.R * f + 0.5f)), (byte)Math.Min(255, (int)(c.G * f + 0.5f)), (byte)Math.Min(255, (int)(c.B * f + 0.5f)));
        }

        private void Ensure(int n)
        {
            if (_state.Length < n)
            {
                Array.Resize(ref _state, n);
                Array.Resize(ref _target, n);
            }
            if (_out.Length != n * 3) _out = new byte[n * 3];
        }

        private void ResetSmoothing()
        {
            Array.Clear(_state, 0, _state.Length);
            Array.Clear(_target, 0, _target.Length);
            _prevAvgLuma = 0;
            _fadeIn = true;
            _autoOff = true;
            _lastFrameAt = -AutoOffTimeoutMs;
        }

        // ------------------------------------------------------------------ network

        // One DDP frame of n LEDs if it changed or the keep-alive is due.
        private void Send(string host, int n, long now, bool force = false)
        {
            int bytes = n * 3;
            bool same = _sent.Length == bytes && _out.AsSpan(0, bytes).SequenceEqual(_sent);
            if (same && !force && now - _lastSendAt < KeepAliveMs) return;
            var endpoint = new IPEndPoint(IPAddress.Parse(host), DdpPort);
            try
            {
                int offset = 0;
                do
                {
                    int len = Math.Min(DdpMaxDataBytes, bytes - offset);
                    bool last = offset + len >= bytes;
                    int size = BuildDdp(_packet, _seq, offset, _out, offset, len, last);
                    _udp.Send(_packet, size, endpoint);
                    offset += len;
                } while (offset < bytes);
                _seq = (byte)(_seq % 15 + 1);
                if (_sent.Length != bytes) _sent = new byte[bytes];
                Buffer.BlockCopy(_out, 0, _sent, 0, bytes);
                _lastSendAt = now;
                Interlocked.Increment(ref _framesSent);
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                _lastError = $"{host}: {ex.Message}";
                if (Interlocked.Increment(ref _failures) % 30 == 1)
                    _log("WledSendError", Invariant($"target={host} failures={_failures} err={ex.Message}"));
            }
        }

        // DDP header (10 bytes) + data. Flags: version 1, push on the last packet of a frame.
        // Data type 0x0B: RGB, 8 bits per channel. Destination 1: the default output.
        public static int BuildDdp(byte[] packet, byte seq, int dataOffset, byte[] data, int start, int len, bool push)
        {
            packet[0] = (byte)(0x40 | (push ? 0x01 : 0x00));
            packet[1] = (byte)(seq & 0x0F);
            packet[2] = 0x0B;
            packet[3] = 0x01;
            packet[4] = (byte)(dataOffset >> 24);
            packet[5] = (byte)(dataOffset >> 16);
            packet[6] = (byte)(dataOffset >> 8);
            packet[7] = (byte)dataOffset;
            packet[8] = (byte)(len >> 8);
            packet[9] = (byte)len;
            Buffer.BlockCopy(data, start, packet, 10, len);
            return 10 + len;
        }

        // The body that switches WLED on or off: the whole controller, or (firstSegment) only
        // segment 0. On also switches the controller itself on, or nothing would show.
        public static string PowerBody(bool on, bool firstSegment) =>
            !firstSegment ? (on ? "{\"on\":true}" : "{\"on\":false}")
            : on ? "{\"on\":true,\"seg\":[{\"id\":0,\"on\":true}]}" : "{\"seg\":[{\"id\":0,\"on\":false}]}";

        public sealed class WledPowerState
        {
            public readonly bool On;
            public readonly bool Segment0On;
            public WledPowerState(bool on, bool segment0On) { On = on; Segment0On = segment0On; }
        }

        public static WledPowerState ParsePowerState(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("WLED state must be an object");
            if (!root.TryGetProperty("on", out var on) || on.ValueKind != JsonValueKind.True && on.ValueKind != JsonValueKind.False)
                throw new JsonException("WLED state must contain boolean on");
            if (!root.TryGetProperty("seg", out var segments) || segments.ValueKind != JsonValueKind.Array)
                throw new JsonException("WLED state must contain boolean on and a segment array");

            foreach (var segment in segments.EnumerateArray())
            {
                if (segment.ValueKind != JsonValueKind.Object
                    || !segment.TryGetProperty("id", out var id) || !id.TryGetInt32(out int segmentId) || segmentId != 0)
                    continue;
                if (segment.TryGetProperty("on", out var segmentOn)
                    && (segmentOn.ValueKind == JsonValueKind.True || segmentOn.ValueKind == JsonValueKind.False))
                    return new WledPowerState(on.GetBoolean(), segmentOn.GetBoolean());
                break;
            }
            throw new JsonException("WLED state does not contain segment 0 power");
        }

        public static string RestoreBody(WledPowerState state, bool firstSegment) =>
            !firstSegment ? $"{{\"on\":{state.On.ToString().ToLowerInvariant()}}}"
            : $"{{\"on\":{state.On.ToString().ToLowerInvariant()},\"seg\":[{{\"id\":0,\"on\":{state.Segment0On.ToString().ToLowerInvariant()}}}]}}";

        private void SetWledState(string host, WledPowerState state, bool firstSegment)
        {
            bool on = firstSegment ? state.On && state.Segment0On : state.On;
            _wledOn = on ? 1 : 0;
            PostPowerBody(host, RestoreBody(state, firstSegment), on);
        }

        // POST /json/state with PowerBody. Fire and forget; on failure the state is unknown, so it
        // is sent again on the next tick that needs it (rate limited by the keep-alive).
        private void SetWledOn(string host, bool on, bool firstSegment)
        {
            _wledOn = on ? 1 : 0;
            PostPowerBody(host, PowerBody(on, firstSegment), on);
        }

        private void PostPowerBody(string host, string body, bool on)
        {
            Task.Run(async () =>
            {
                try
                {
                    await PostPowerBodyAsync(host, body).ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    _lastError = $"{host}: power {(on ? "on" : "off")}: {ex.Message}";
                    await Task.Delay(KeepAliveMs).ConfigureAwait(false);
                    _wledOn = -1;
                    _darkActionDone = false;
                    _tvOffActionDone = false;
                }
                catch (OperationCanceledException) { }
            });
        }

        private async Task PostPowerBodyAsync(string host, string body)
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var res = await _http.PostAsync($"http://{host}/json/state", content, _stop.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)res.StatusCode}");
        }

        // ------------------------------------------------------------------ status

        // Status panel section (the "esp32" key of the service status: the LED controller output).
        public void WriteStatus(Utf8JsonWriter w)
        {
            var found = _finder.Found;
            w.WriteStartObject();
            w.WriteBoolean("enabled", true);
            w.WriteStartArray("hosts");
            if (found != null) w.WriteStringValue(found.Host);
            w.WriteEndArray();
            w.WriteNumber("framesSent", Interlocked.Read(ref _framesSent));
            w.WriteNumber("sendErrors", Volatile.Read(ref _failures));
            string error = _lastError;
            if (!string.IsNullOrEmpty(_tvPowerError))
                error = string.IsNullOrEmpty(error) ? _tvPowerError : error + "; " + _tvPowerError;
            w.WriteString("lastError", error);
            w.WriteString("kind", "wled");
            w.WriteBoolean("searching", found == null && _finder.Scanning);
            if (found != null)
            {
                w.WriteString("name", found.Name);
                w.WriteString("version", found.Version);
                w.WriteNumber("wledLeds", found.LedCount);
            }
            // Every WLED on the network, for the launcher to list (the one in use included).
            w.WriteStartArray("found");
            foreach (var c in _finder.All)
            {
                w.WriteStartObject();
                w.WriteString("host", c.Host);
                w.WriteString("name", c.Name);
                w.WriteString("version", c.Version);
                w.WriteNumber("leds", c.LedCount);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        // The ESP32 /metrics shape (Esp32Metrics), from what the TV knows.
        public void WriteMetrics(Utf8JsonWriter w)
        {
            long now = _clock.ElapsedMilliseconds;
            long last = Interlocked.Read(ref _lastFrameInAt);
            long heap = GC.GetTotalMemory(false);
            w.WriteStartObject();
            w.WriteNumber("heap_free", 0);
            w.WriteNumber("heap_total", heap);
            w.WriteNumber("heap_min", 0);
            w.WriteNumber("uptime_s", now / 1000);
            w.WriteNumber("cpu_mhz", 0);
            w.WriteNumber("power_w", 0);
            w.WriteBoolean("power_limited", false);
            w.WriteNumber("frames_rx", Interlocked.Read(ref _framesIn));
            w.WriteNumber("last_frame_ms", last < 0 ? 0 : now - last);
            w.WriteNumber("config_rev", _configRev);
            w.WriteEndObject();
        }

        public void Dispose()
        {
            _stop.Cancel();
            if (_thread.IsAlive && _thread != Thread.CurrentThread) _thread.Join(1000);
            _udp.Dispose();
            _http.Dispose();
        }
    }
}
