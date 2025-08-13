using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// UdpPressureAudioHub (low-latency LRA)
/// - Receives pressure via UDP (8899 by default): "1234.5" or CSV "...,...,...,1234.5".
/// - Maps force -> Rigidbody.mass (hand/press logic unchanged).
/// - Procedural LRA output:
///     • contact gating (only vibrate on touch),
///     • change gating (ignore micro jitter),
///     • onset "thump" + brief reverse on release,
///     • optional tick mode (pulses vs continuous).
/// - Low latency:
///     • drains UDP backlog and uses newest packet,
///     • computes target amplitude on the UDP thread (~125 Hz),
///     • audio thread ramps envelope per sample toward that target,
///     • requests small DSP buffer at startup.
/// - HUD (F10): packet stats + raw/clamped/norm/mass + contact/delta.
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(AudioSource))]
public class UdpPressureAudioHub : MonoBehaviour
{
    // ---------- UDP ----------
    [Header("UDP")]
    [Tooltip("Port to listen on (Python sender uses 8899).")]
    public int listenPort = 8899;
    [Tooltip("Also accept 'PRESSURE:123' payloads.")]
    public bool allowPressureLabel = false;

    [Header("Low-latency options")]
    [Tooltip("Drain socket each receive and only use newest packet.")]
    public bool dropStalePackets = true;
    [Tooltip("Receive buffer size in bytes. Small caps backlog; OS drops oldest when full.")]
    public int receiveBufferBytes = 8192;

    // ---------- Force → Mass ----------
    [Header("Force → Mass Mapping")]
    [Tooltip("Expected raw sender range.")]
    public float inputMin = 0f;
    public float inputMax = 2000f;
    [Tooltip("Applied to targetRigidbody.mass = Lerp(massMin, massMax, normalizedForce).")]
    public float massMin = 0f;
    public float massMax = 300f;
    [Tooltip("The Rigidbody your experiment reads for thresholds.")]
    public Rigidbody targetRigidbody;

    // ---------- Contact gating ----------
    [Header("Contact Gating")]
    [Tooltip("Require hand-bridge contact to vibrate.")]
    public bool requireContact = true;
    [Tooltip("Layers considered 'bridge'.")]
    public LayerMask bridgeLayers;
    [Tooltip("Optional: if collisions aren't wired, probe around this collider's center.")]
    public Collider probeCollider;
    [Tooltip("Probe radius (meters) for OverlapSphere if using probeCollider).")]
    public float probeRadius = 0.02f;

    // runtime contact state
    int _bridgeContacts = 0;
    volatile bool _isTouching = false;

    // ---------- Change gating ----------
    [Header("Change Gating")]
    [Tooltip("No vibration unless |Δforce| >= this (raw units after scaling/clamp).")]
    public float minChangeUnits = 2f;

    // ---------- LRA base tone per material ----------
    [Header("LRA Base Frequencies (material 1..3)")]
    public float baseFreqMat1 = 220f;  // hard
    public float baseFreqMat2 = 190f;  // medium
    public float baseFreqMat3 = 170f;  // soft

    [Header("Material Output Gains")]
    [Range(0f, 2f)] public float gainMat1 = 0.6f;
    [Range(0f, 2f)] public float gainMat2 = 0.9f;
    [Range(0f, 2f)] public float gainMat3 = 1.1f;

    [Header("Filtering (very small = low latency)")]
    [Tooltip("Low-pass smoothing of pressure (seconds). Keep small for low latency.")]
    public float pressureSmooth = 0.012f;
    [Tooltip("Below this normalized pressure, mute output.")]
    [Range(0f, 0.3f)] public float contactGate = 0.01f;

    [Header("Envelope (audio thread)")]
    [Tooltip("Attack time of the vibration envelope (seconds).")]
    public float attackTime = 0.004f;
    [Tooltip("Release time of the vibration envelope (seconds).")]
    public float releaseTime = 0.030f;

    [Header("Onset/Release")]
    [Tooltip("Up-slope threshold (units/sec, normalized) for onset thump.")]
    public float onsetSlopeThreshold = 1.2f;
    [Tooltip("Burst strength scaling for onset.")]
    public float onsetBurstGain = 0.22f;
    [Tooltip("Burst decay time (s).")]
    public float onsetBurstDecay = 0.020f;
    [Tooltip("Down-slope threshold (negative) for release 'reverse'.")]
    public float releaseSlopeThreshold = -1.2f;
    [Tooltip("How long to flip polarity on release (s).")]
    public float reverseBurstDuration = 0.018f;

    [Header("Tick Mode (pulses instead of continuous)")]
    public bool tickMode = true;
    [Tooltip("Tick rate at low pressure (Hz).")]
    public float tickRateMinHz = 14f;
    [Tooltip("Tick rate at high pressure (Hz).")]
    public float tickRateMaxHz = 70f;
    [Tooltip("Duty cycle of each tick (0..1).")]
    [Range(0.02f, 0.5f)] public float tickDuty = 0.12f;

    [Header("Soft-Material Texture (optional)")]
    [Tooltip("Slow AM rate for tactile 'grain'.")]
    public float textureRateHz = 18f;
    [Tooltip("Max AM depth at high softness.")]
    [Range(0f, 0.5f)] public float textureDepthSoft = 0.15f;

    [Header("Deformation Influence")]
    [Range(0f, 1f)]
    [Tooltip("0.1–0.4 hard, 0.5–0.9 soft. Boosts amplitude slightly when soft.")]
    public float maxDeformation = 0f;

    // ---------- Diagnostics ----------
    [Header("Diagnostics")]
    public bool verboseLog = false;
    public bool debugOverlay = true;
    public bool debugConsoleEachPacket = false;
    [Tooltip("If no packets arrive for this many seconds, HUD shows STALE.")]
    public float staleAfterSeconds = 0.5f;
    public KeyCode toggleOverlayKey = KeyCode.F10;

    // ---------- Internals: UDP / parsing (async) ----------
    UdpClient _udp;
    CancellationTokenSource _cts;
    Task _recvTask;
    System.Diagnostics.Stopwatch _udpClock = new System.Diagnostics.Stopwatch();
    double _udpLastSec = 0.0;

    // packet stats
    volatile float _latestForce;         // last parsed force
    volatile bool _gotPacketFlip;        // stamped in Update
    long _packetCount = 0, _parsedCount = 0, _invalidCount = 0;
    long _lastCount = 0;
    float _lastHzStamp = 0f;
    float _avgHz = 0f;
    float _lastPacketTime = -999f;       // main-thread time when last packet seen
    float _lastPacketAge = 999f;

    string _lastPayload = "";
    float _rawForceLast = 0f;            // HUD raw
    float _clampedForceLast = 0f;        // HUD clamped
    float _prevClampedForce = 0f;
    float _lastDeltaUnits = 0f;

    static readonly Regex LastNumber =
        new Regex(@"(-?\d+(?:\.\d+)?(?:[eE][\+\-]?\d+)?)\s*$", RegexOptions.Compiled);

    // ---------- Internals: audio & synthesis ----------
    AudioSource _src;
    int _materialIndex = 0;              // 0..2

    int _sampleRate = 48000;             // cached on main thread
    void OnAudioConfigChanged(bool _) { _sampleRate = AudioSettings.outputSampleRate; }

    // UDP-side state (computed at ~125 Hz)
    float _pFilt = 0f, _lastPFilt = 0f;
    float _burst = 0f;
    float _reverseTimer = 0f;
    float _texPhase = 0f;
    float _tickPhase = 0f;

    // Audio-thread state
    float _phase = 0f;
    float _envAudio = 0f;                // envelope value on audio thread (for HUD)

    // SHARED targets (written by UDP thread, read by audio thread)
    volatile float _targetAmp = 0f;      // 0..1
    volatile float _targetPolarity = 1f; // +1/-1
    volatile float _targetFreq = 190f;   // Hz

    // expose for other scripts/UI
    [NonSerialized] public float normalizedForce01 = 0f;
    [NonSerialized] public int adjustedForceInt = 0;
    float _lastMassApplied = 0f;

    bool _overlayVisible;

    // ---------- Unity lifecycle ----------
    void Awake()
    {
        // Try to push Unity to best-latency DSP buffer
        var cfg = AudioSettings.GetConfiguration();
        if (cfg.dspBufferSize > 256) { cfg.dspBufferSize = 256; AudioSettings.Reset(cfg); }
        _sampleRate = AudioSettings.outputSampleRate;

        _src = GetComponent<AudioSource>();
        _src.playOnAwake = false;
        _src.loop = true;     // procedural audio via OnAudioFilterRead
        _src.spatialBlend = 0f;

        AudioSettings.OnAudioConfigurationChanged += OnAudioConfigChanged;
        _overlayVisible = debugOverlay;
    }

    void OnEnable()
    {
        // ensure a clip so OnAudioFilterRead runs consistently on all platforms
        if (_src.clip == null)
        {
            _src.clip = AudioClip.Create("procedural-hub-silence", Mathf.Max(1, _sampleRate), 1, _sampleRate, false);
        }

        StartUdpReceiver();
        if (!_src.isPlaying) _src.Play(); // start callback

        // reset visible/main-thread state
        _lastPacketTime = -999f; _lastPacketAge = 999f;
        _avgHz = 0f; _lastHzStamp = Time.realtimeSinceStartup; _lastCount = 0;
        _bridgeContacts = 0; _isTouching = !requireContact; // allowed if not requiring contact
    }

    void OnDisable()
    {
        if (_src.isPlaying) _src.Stop();
        StopUdpReceiver();
    }

    void OnDestroy()
    {
        StopUdpReceiver();
        AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigChanged;
    }

    void Update()
    {
        if (Input.GetKeyDown(toggleOverlayKey))
            _overlayVisible = !_overlayVisible;

        // Contact probe fallback if collisions aren't set up
        if (requireContact)
        {
            bool touching = _bridgeContacts > 0;
            if (!touching && probeCollider != null)
            {
                var pos = probeCollider.bounds.center;
                var hits = Physics.OverlapSphere(pos, Mathf.Max(0.001f, probeRadius), bridgeLayers, QueryTriggerInteraction.Collide);
                touching = hits != null && hits.Length > 0;
            }
            _isTouching = touching; // volatile write for UDP thread
        }
        else
        {
            _isTouching = true;
        }

        // Map latest force to mass every frame (visual/physics path)
        ProcessForceForMass(_latestForce);

        // If a new packet arrived this frame, stamp the time
        if (_gotPacketFlip)
        {
            _lastPacketTime = Time.realtimeSinceStartup;
            _gotPacketFlip = false;
        }

        // Update packet-rate estimate (main thread)
        float now = Time.realtimeSinceStartup;
        float dtHz = now - _lastHzStamp;
        if (dtHz >= 0.2f)
        {
            long diff = _packetCount - _lastCount;
            float instHz = (diff > 0 && dtHz > 0f) ? diff / dtHz : 0f;
            _avgHz = Mathf.Lerp(_avgHz, instHz, 0.3f);
            _lastCount = _packetCount;
            _lastHzStamp = now;
        }
        _lastPacketAge = (_lastPacketTime > 0f) ? now - _lastPacketTime : 999f;

        // If stream went stale, fade target toward zero (audio thread will envelope it)
        if (_lastPacketAge > staleAfterSeconds * 1.5f)
            _targetAmp = 0f;
    }

    // ---------- Public API ----------
    public void SetMaterialConstant(int materialConst)
    {
        int idx = Mathf.Clamp(materialConst - 1, 0, 2);
        _materialIndex = idx;
        _targetFreq = (idx == 0) ? baseFreqMat1 : (idx == 1) ? baseFreqMat2 : baseFreqMat3;
    }

    public void SetMaxDeformation(float v) { maxDeformation = Mathf.Clamp01(v); }
    public void InjectForce(float force) { _latestForce = force; _gotPacketFlip = true; }

    // ---------- UDP receiver (async, drops stale) ----------
    void StartUdpReceiver()
    {
        try
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Any, listenPort));
            _udp.Client.ReceiveBufferSize = Mathf.Max(1024, receiveBufferBytes);
            _udp.EnableBroadcast = true;
            _cts = new CancellationTokenSource();
            _udpClock.Restart();
            _udpLastSec = _udpClock.Elapsed.TotalSeconds;
            _recvTask = ReceiveLoop(_cts.Token);
            if (verboseLog) UnityEngine.Debug.Log($"[UdpPressureAudioHub] Listening on {listenPort} (dropStale={dropStalePackets}, buf={_udp.Client.ReceiveBufferSize}B)");
        }
        catch (Exception e)
        {
            UnityEngine.Debug.LogError($"[UdpPressureAudioHub] UDP start failed: {e.Message}");
        }
    }

    void StopUdpReceiver()
    {
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Close(); } catch { }
        _recvTask = null; _cts = null; _udp = null;
    }

    async Task ReceiveLoop(CancellationToken ct)
    {
        var ep = new IPEndPoint(IPAddress.Any, listenPort);

        while (!ct.IsCancellationRequested)
        {
            byte[] data;
            try
            {
                var res = await _udp.ReceiveAsync();
                data = res.Buffer;

                if (dropStalePackets)
                {
                    while (_udp.Available > 0)
                    {
                        data = _udp.Receive(ref ep); // non-blocking when Available > 0
                        _packetCount++;              // count drained
                    }
                }
            }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { if (verboseLog) UnityEngine.Debug.LogException(ex); continue; }

            _packetCount++;

            string s = Encoding.UTF8.GetString(data).Trim();
            _lastPayload = s;

            if (allowPressureLabel && s.StartsWith("PRESSURE:", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(9).Trim();

            if (TryParseForceLenient(s, out float force))
            {
                _parsedCount++;
                _rawForceLast = force;
                _latestForce = force;    // for mass mapping on main thread
                _gotPacketFlip = true;

                // Compute low-latency target amplitude immediately (UDP thread)
                double nowSec = _udpClock.Elapsed.TotalSeconds;
                float dt = (float)Math.Max(1e-4, nowSec - _udpLastSec);
                _udpLastSec = nowSec;

                ComputeTargetsFromForce_UDP(force, dt);
            }
            else
            {
                _invalidCount++;
                if (verboseLog) UnityEngine.Debug.LogWarning($"[Hub RX] Unparsed payload: '{_lastPayload}'");
            }
        }
    }

    // CSV 4th field, single number, or "last number on the line"
    static bool TryParseForceLenient(string s, out float force)
    {
        var parts = s.Split(',');
        if (parts.Length >= 4 &&
            float.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out force))
            return true;

        if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out force))
            return true;

        var m = LastNumber.Match(s);
        if (m.Success &&
            float.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out force))
            return true;

        string swapped = s.Replace(',', '.');
        if (float.TryParse(swapped, NumberStyles.Float, CultureInfo.InvariantCulture, out force))
            return true;

        force = 0f;
        return false;
    }

    // ---------- Mass mapping (main thread) ----------
    void ProcessForceForMass(float incomingForce)
    {
        float scaling = (maxDeformation <= 0.4f) ? 0.4f : 0.4f + ((maxDeformation - 0.4f) * 2.0f);
        float scaled = incomingForce * scaling;
        float clamped = Mathf.Clamp(scaled, inputMin, inputMax);
        _clampedForceLast = clamped;

        float t = (clamped - inputMin) / Mathf.Max(0.0001f, inputMax - inputMin);
        t = Mathf.Clamp01(t);

        adjustedForceInt = Mathf.RoundToInt(clamped);
        normalizedForce01 = t;

        if (targetRigidbody != null)
        {
            _lastMassApplied = Mathf.Lerp(massMin, massMax, t);
            targetRigidbody.mass = _lastMassApplied;
        }
    }

    // ---------- UDP thread: compute target amp/freq/polarity quickly ----------
    void ComputeTargetsFromForce_UDP(float incomingForce, float dt)
    {
        float scaling = (maxDeformation <= 0.4f) ? 0.4f : 0.4f + ((maxDeformation - 0.4f) * 2.0f);
        float scaled = incomingForce * scaling;
        float clamped = Mathf.Clamp(scaled, inputMin, inputMax);

        _lastDeltaUnits = Math.Abs(clamped - _prevClampedForce);
        _prevClampedForce = clamped;

        float t = (clamped - inputMin) / Math.Max(0.0001f, inputMax - inputMin);
        t = Mathf.Clamp01(t);

        // 1) Low-pass normalized pressure
        float alphaLP = 1f - (float)Math.Exp(-dt / Math.Max(1e-3f, pressureSmooth));
        _pFilt += alphaLP * (t - _pFilt);

        // 2) Slope (units/sec in normalized domain)
        float slope = (_pFilt - _lastPFilt) / Math.Max(1e-4f, dt);
        _lastPFilt = _pFilt;

        // 3) Onset burst and reverse timer
        if (slope > onsetSlopeThreshold)
            _burst = Math.Min(1f, _burst + (slope - onsetSlopeThreshold) * onsetBurstGain * dt);
        if (slope < releaseSlopeThreshold)
            _reverseTimer = reverseBurstDuration;

        _burst *= (float)Math.Exp(-dt / Math.Max(1e-3f, onsetBurstDecay));
        _reverseTimer = Math.Max(0f, _reverseTimer - dt);

        // 4) Base amplitude from pressure (perceptual gamma)
        float gamma = 0.7f;
        float gatedByPressure = Mathf.Clamp01((_pFilt - contactGate) / Math.Max(1e-4f, 1f - contactGate));
        float aBase = (float)Math.Pow(gatedByPressure, gamma);

        // Material gains
        float g = (_materialIndex == 0) ? gainMat1 : (_materialIndex == 1) ? gainMat2 : gainMat3;
        aBase *= g;

        // Softness bias
        float softBias = Mathf.Lerp(1.0f, 1.25f, Mathf.Clamp01((maxDeformation - 0.4f) / 0.5f));
        aBase *= softBias;

        // 5) Contact + change gating
        bool changeOK = _lastDeltaUnits >= minChangeUnits;
        bool allowed = (!_isTouching && requireContact) ? false : changeOK;

        float aTarget = allowed ? Mathf.Clamp01(aBase + _burst) : 0f;

        // 6) Tick mode (pulse gating) using UDP dt
        if (tickMode && aTarget > 0f)
        {
            float tickRate = Mathf.Lerp(tickRateMinHz, tickRateMaxHz, _pFilt);
            _tickPhase += dt * Math.Max(1f, tickRate);
            if (_tickPhase >= 1f) _tickPhase -= (float)Math.Floor(_tickPhase);
            float gate = (_tickPhase < Mathf.Clamp01(tickDuty)) ? 1f : 0f;
            aTarget *= gate;
        }

        // 7) Publish targets for the audio thread (volatile writes)
        _targetAmp = aTarget;
        _targetPolarity = (_reverseTimer > 0f) ? -1f : 1f;
        _targetFreq = (_materialIndex == 0) ? baseFreqMat1 : (_materialIndex == 1) ? baseFreqMat2 : baseFreqMat3;
    }

    // ---------- Audio thread ----------
    void OnAudioFilterRead(float[] data, int channels)
    {
        int sr = (_sampleRate > 0) ? _sampleRate : 48000;

        // Convert attack/release times to 1st-order smoothing per sample
        float attA = 1f - Mathf.Exp(-1f / Mathf.Max(1f, attackTime * sr));
        float relA = 1f - Mathf.Exp(-1f / Mathf.Max(1f, releaseTime * sr));

        float freq = _targetFreq;          // read once, acceptable latency if material changes
        float pol = _targetPolarity;
        float step = 2f * Mathf.PI * freq / sr;

        for (int i = 0; i < data.Length; i += channels)
        {
            float aT = _targetAmp;         // read frequently for lowest latency
            float alpha = (aT > _envAudio) ? attA : relA;
            _envAudio += alpha * (aT - _envAudio);

            _phase += step;
            if (_phase > 2f * Mathf.PI) _phase -= 2f * Mathf.PI;

            float s = Mathf.Sin(_phase) * _envAudio * pol;
            for (int c = 0; c < channels; c++)
                data[i + c] = s;
        }
    }

    // ---------- Collision/Trigger contact hooks ----------
    bool IsBridgeLayer(int layer) => ((bridgeLayers.value & (1 << layer)) != 0);
    void OnCollisionEnter(Collision c) { if (requireContact && IsBridgeLayer(c.collider.gameObject.layer)) _bridgeContacts++; }
    void OnCollisionExit(Collision c)  { if (requireContact && IsBridgeLayer(c.collider.gameObject.layer)) _bridgeContacts = Mathf.Max(0, _bridgeContacts - 1); }
    void OnTriggerEnter(Collider other){ if (requireContact && IsBridgeLayer(other.gameObject.layer)) _bridgeContacts++; }
    void OnTriggerExit(Collider other) { if (requireContact && IsBridgeLayer(other.gameObject.layer)) _bridgeContacts = Mathf.Max(0, _bridgeContacts - 1); }

    // ---------- Debug overlay ----------
    void OnGUI()
    {
        if (!_overlayVisible) return;

        var w = 640f; var h = 235f;
        var rect = new Rect(12f, 12f, w, h);
        GUI.color = new Color(0f, 0f, 0f, 0.7f); GUI.Box(rect, GUIContent.none); GUI.color = Color.white;
        GUILayout.BeginArea(rect); GUILayout.Space(6f);

        bool stale = _lastPacketAge > staleAfterSeconds;

        GUI.contentColor = Color.cyan;
        GUILayout.Label("UDP Pressure Debug (Low-Latency LRA)");
        GUI.contentColor = Color.white;

        GUILayout.Label(
            $"SR: {_sampleRate} Hz | Port {listenPort} | Packets: {_packetCount} (parsed {_parsedCount}, invalid {_invalidCount}) " +
            $"| ~{_avgHz:0.0} Hz | Last {_lastPacketAge:0.000}s ago | {(stale ? "STALE" : "OK")}");

        GUILayout.Label($"Contact: {(_isTouching ? "YES" : "no")} | Δunits: {_lastDeltaUnits:0.###} (min {minChangeUnits})");
        GUILayout.Label($"Force raw:{_rawForceLast:0.###}  clamped:{_clampedForceLast:0.###}  norm:{normalizedForce01:0.000}  Mass:{_lastMassApplied:0.00}");
        GUILayout.Label($"Mat {_materialIndex + 1} | f0≈{_targetFreq:0} Hz | pFilt:{_pFilt:0.000} env:{_envAudio:0.000} ampTgt:{_targetAmp:0.000} | Polarity:{(_targetPolarity < 0 ? "REV" : "FWD")}");

        string payload = _lastPayload;
        if (!string.IsNullOrEmpty(payload) && payload.Length > 110) payload = payload.Substring(0, 110) + " …";
        GUI.contentColor = new Color(1f, 1f, 1f, 0.85f);
        GUILayout.Label($"Last payload: {payload}");
        GUI.contentColor = Color.white;

        GUILayout.FlexibleSpace();
        GUI.contentColor = new Color(1f, 1f, 1f, 0.6f);
        GUILayout.Label($"Toggle overlay: {toggleOverlayKey} | Stale>{staleAfterSeconds:0.###}s");
        GUI.contentColor = Color.white;

        GUILayout.EndArea();
    }
}
