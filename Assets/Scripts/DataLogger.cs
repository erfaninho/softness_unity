using System;
using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// DataLogger
/// - Samples every 'sampleInterval' seconds.
/// - Columns:
///   time_s, block_condition, raw_force_units, norm_force_0_1,
///   audio_volume, audio_clip, vibration_volume, vibration_clip,
///   audio_isPlaying, vibration_isPlaying, participant_rating
/// - Saves one CSV when exiting Play Mode (Editor) or on app quit (build).
/// - Auto-finds components by common type names if references are left empty.
/// - Uses reflection for private fields in your experiment & hub scripts.
/// </summary>
[DisallowMultipleComponent]
public class DataLogger : MonoBehaviour
{
    [Header("Sampling")]
    [Tooltip("Seconds between samples")]
    public float sampleInterval = 0.2f;

    [Header("Where to save")]
    public SaveTarget saveTarget = SaveTarget.PersistentDataPath;

    [Tooltip("Used only if SaveTarget = CustomFolder")]
    public string customFolder = "";

    public enum SaveTarget { PersistentDataPath, Desktop, CustomFolder }

    [Header("References (auto-detected if left empty)")]
    [Tooltip("Your experiment controller (e.g., pick_option / experimentLogic / SelectableObjectManager).")]
    public MonoBehaviour experimentBehaviour;

    [Tooltip("Your force hub (e.g., UdpPressureAudioHub).")]
    public MonoBehaviour pressureHubBehaviour;

    [Tooltip("Audio channel for sound.")]
    public AudioSource audioSource;

    [Tooltip("Audio channel for vibration.")]
    public AudioSource vibrationSource;

    [Header("Auto-find type names (optional)")]
    [Tooltip("Try these type names first when auto-finding the experiment component.")]
    public string[] experimentTypeNameCandidates = new[] {
        "pick_option", "experimentLogic", "SelectableObjectManager"
    };

    [Tooltip("Try these type names first when auto-finding the hub component.")]
    public string[] hubTypeNameCandidates = new[] {
        "UdpPressureAudioHub", "massReceiver"
    };

    [Header("Optional")]
    public string participantIdOverride;

    // Runtime
    private float _t = 0f;
    private bool _running = false;
    private bool _written = false;
    private string _csvPath;
    private string _folderPath;

    // Reflection caches for experiment controller
    FieldInfo fiConditions;        // int[] or similar
    FieldInfo fiSequenceCounter;   // int
    FieldInfo fiConditionCounter;  // int
    FieldInfo fiUserPicked;        // bool
    FieldInfo fiPickedNumber;      // int/float (rating)
    FieldInfo fiParticipantId;     // string

    // Reflection caches for hub
    FieldInfo fiNorm01Public;      // float normalizedForce01
    FieldInfo fiAdjForcePublic;    // int/float adjustedForceInt

    // Latest known rating (persists until updated)
    private float _latestRating = float.NaN;
    private bool _lastUserPicked = false;

    // Row buffer
    struct Row
    {
        public float time;
        public int blockCondition;
        public float rawForce;
        public float normForce;
        public float audioVol;
        public string audioClip;
        public float vibVol;
        public string vibClip;
        public bool audioPlaying;
        public bool vibPlaying;
        public float rating;
    }
    private readonly List<Row> rows = new List<Row>(1024);

    // -------------------- Unity lifecycle --------------------

    void Awake()
    {
        // Auto-find experiment
        if (experimentBehaviour == null)
            experimentBehaviour = FindComponentByCandidates(experimentTypeNameCandidates);

        // Auto-find hub
        if (pressureHubBehaviour == null)
            pressureHubBehaviour = FindComponentByCandidates(hubTypeNameCandidates);

        // Try to grab audio/vib sources off the experiment controller if not assigned
        if (experimentBehaviour != null)
        {
            if (audioSource == null)
                audioSource = GetPublicField<AudioSource>(experimentBehaviour, "soundSetup");
            if (vibrationSource == null)
                vibrationSource = GetPublicField<AudioSource>(experimentBehaviour, "vibrationSetup");
        }

        BindExperimentReflection();
        BindHubReflection();

        _folderPath = ResolveFolderPath(saveTarget, customFolder);
        SafeEnsureDirectory(_folderPath);

        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        _csvPath = Path.Combine(_folderPath, $"datalog_{stamp}.csv");

#if UNITY_EDITOR
        // In the Editor, reliably catch exit from Play Mode
        EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
        EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
#endif
    }

    void OnEnable()
    {
        rows.Clear();
        _t = 0f;
        _running = true;
        InvokeRepeating(nameof(SampleOnce), sampleInterval, sampleInterval);
    }

    void Update()
    {
        _t += Time.deltaTime;

        // Track rating updates: grab pickedNumber the moment userPicked flips true
        bool userPicked = ReadBool(experimentBehaviour, fiUserPicked, false);
        if (userPicked && !_lastUserPicked)
        {
            float picked = ReadFloat(experimentBehaviour, fiPickedNumber, float.NaN);
            if (!float.IsNaN(picked)) _latestRating = picked;
        }
        _lastUserPicked = userPicked;
    }

    void OnDisable()
    {
        // Called when exiting Play Mode with domain reload, and on normal destroy
        TryWriteOnce("OnDisable");
    }

    void OnApplicationQuit()
    {
        // Called in builds; flaky in Editor hence the PlayMode hook too
        TryWriteOnce("OnApplicationQuit");
    }

    void OnDestroy()
    {
#if UNITY_EDITOR
        EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
#endif
    }

#if UNITY_EDITOR
    void OnPlayModeStateChanged(PlayModeStateChange state)
    {
        if (state == PlayModeStateChange.ExitingPlayMode)
            TryWriteOnce("ExitingPlayMode(Editor)");
    }
#endif

    // -------------------- Sampling & writing --------------------

    void SampleOnce()
    {
        // Condition index or code
        int blockCondition = InferCurrentCondition();

        // Forces from hub
        float norm = ReadHubNormalized01();
        float rawUnits = ReadHubAdjustedForce();

        // Audio/vibration states
        float aVol = audioSource ? audioSource.volume : -1f;
        bool aPlay = audioSource ? audioSource.isPlaying : false;
        string aClip = audioSource && audioSource.clip ? audioSource.clip.name : "";

        float vVol = vibrationSource ? vibrationSource.volume : -1f;
        bool vPlay = vibrationSource ? vibrationSource.isPlaying : false;
        string vClip = vibrationSource && vibrationSource.clip ? vibrationSource.clip.name : "";

        rows.Add(new Row
        {
            time = Round3(_t),
            blockCondition = blockCondition,
            rawForce = rawUnits,
            normForce = norm,
            audioVol = aVol,
            audioClip = aClip,
            vibVol = vVol,
            vibClip = vClip,
            audioPlaying = aPlay,
            vibPlaying = vPlay,
            rating = _latestRating
        });
    }

    void TryWriteOnce(string reason)
    {
        if (_written) return;
        _written = true;

        if (_running)
        {
            _running = false;
            CancelInvoke(nameof(SampleOnce));
        }

        WriteCsv(reason);
    }

    void WriteCsv(string reasonTag = "")
    {
        try
        {
            var sb = new StringBuilder(64 * (rows.Count + 16));

            string pid = !string.IsNullOrWhiteSpace(participantIdOverride)
                         ? participantIdOverride
                         : ReadString(experimentBehaviour, fiParticipantId, "");

            // Header meta
            sb.AppendLine("# Data log");
            sb.AppendLine($"# participant_id,{Sanitize(pid)}");
            sb.AppendLine($"# project_version,{Sanitize(Application.version)}");
            sb.AppendLine($"# unity_time_scale,{Time.timeScale}");
            sb.AppendLine($"# sample_interval_s,{sampleInterval}");
            sb.AppendLine($"# saved_via,{reasonTag}");
            sb.AppendLine();

            // Column header
            sb.AppendLine("time_s,block_condition,raw_force_units,norm_force_0_1,audio_volume,audio_clip,vibration_volume,vibration_clip,audio_isPlaying,vibration_isPlaying,participant_rating");

            // Rows
            foreach (var r in rows)
            {
                string ratingStr = float.IsNaN(r.rating) ? "" : r.rating.ToString("0.###");
                sb.AppendFormat("{0},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10}\n",
                    r.time.ToString("0.###"),
                    r.blockCondition,
                    FloatOrBlank(r.rawForce),
                    FloatOrBlank(r.normForce),
                    FloatOrBlank(r.audioVol),
                    Sanitize(r.audioClip),
                    FloatOrBlank(r.vibVol),
                    Sanitize(r.vibClip),
                    r.audioPlaying ? 1 : 0,
                    r.vibPlaying ? 1 : 0,
                    ratingStr
                );
            }

            File.WriteAllText(_csvPath, sb.ToString(), Encoding.UTF8);
            Debug.Log($"[DataLogger] CSV saved to:\n{_csvPath}\n[DataLogger] Folder:\n{_folderPath}");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[DataLogger] Failed to save CSV to '{_csvPath}': {ex.Message}");
        }
    }

    // -------------------- Reflection binding --------------------

    void BindExperimentReflection()
    {
        if (experimentBehaviour == null) return;
        var t = experimentBehaviour.GetType();
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        fiConditions = t.GetField("conditions", flags);
        fiSequenceCounter = t.GetField("sequenceCounter", flags);
        fiConditionCounter = t.GetField("conditionCounter", flags);
        fiUserPicked = t.GetField("userPicked", flags);
        fiPickedNumber = t.GetField("pickedNumber", flags);
        fiParticipantId = t.GetField("participant_id", flags);

        // If audio/vib still missing, try public fields
        if (audioSource == null) audioSource = GetPublicField<AudioSource>(experimentBehaviour, "soundSetup");
        if (vibrationSource == null) vibrationSource = GetPublicField<AudioSource>(experimentBehaviour, "vibrationSetup");
    }

    void BindHubReflection()
    {
        if (pressureHubBehaviour == null) return;
        var t = pressureHubBehaviour.GetType();
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        fiNorm01Public = t.GetField("normalizedForce01", flags);
        fiAdjForcePublic = t.GetField("adjustedForceInt", flags);
    }

    // -------------------- Readers --------------------

    int InferCurrentCondition()
    {
        if (experimentBehaviour != null && fiConditions != null)
        {
            int cc = ReadInt(experimentBehaviour, fiConditionCounter, int.MinValue);
            if (cc == int.MinValue)
            {
                // crude fallback from sequenceCounter (e.g. 30 steps per condition)
                int sc = ReadInt(experimentBehaviour, fiSequenceCounter, 0);
                cc = (sc >= 0) ? sc / 30 : 0;
            }

            Array cond = fiConditions.GetValue(experimentBehaviour) as Array;
            if (cond != null && cc >= 0 && cc < cond.Length)
            {
                object v = cond.GetValue(cc);
                if (v is int i) return i;
            }
        }

        // Final fallback: infer from channel volumes
        int audioOn = (audioSource && audioSource.volume > 0.01f) ? 1 : 0;
        int vibOn = (vibrationSource && vibrationSource.volume > 0.01f) ? 1 : 0;
        if (audioOn == 0 && vibOn == 1) return 0; // vib only
        if (audioOn == 1 && vibOn == 0) return 1; // audio only
        if (audioOn == 1 && vibOn == 1) return 3; // audio+vib
        return 999; // unknown/neutral
    }

    float ReadHubNormalized01()
    {
        if (pressureHubBehaviour == null || fiNorm01Public == null) return float.NaN;
        try
        {
            object v = fiNorm01Public.GetValue(pressureHubBehaviour);
            if (v is float f) return f;
        }
        catch { }
        return float.NaN;
    }

    float ReadHubAdjustedForce()
    {
        if (pressureHubBehaviour == null || fiAdjForcePublic == null) return float.NaN;
        try
        {
            object v = fiAdjForcePublic.GetValue(pressureHubBehaviour);
            if (v is int i) return i;
            if (v is float f) return f;
        }
        catch { }
        return float.NaN;
    }

    // -------------------- Helpers --------------------

    MonoBehaviour FindComponentByCandidates(string[] candidates)
    {
        if (candidates != null)
        {
            foreach (var name in candidates)
            {
                var mb = FindObjectOfTypeByName(name);
                if (mb != null) return mb;
            }
        }
        // fallback: first thing with the fields we expect
        foreach (var m in FindObjectsOfType<MonoBehaviour>())
        {
            var t = m.GetType();
            if (t.GetField("conditions", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null &&
                t.GetField("userPicked", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null)
                return m;
        }
        return null;
    }

    MonoBehaviour FindObjectOfTypeByName(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return null;
        foreach (var m in FindObjectsOfType<MonoBehaviour>())
        {
            if (string.Equals(m.GetType().Name, typeName, StringComparison.OrdinalIgnoreCase))
                return m;
        }
        return null;
    }

    T GetPublicField<T>(MonoBehaviour obj, string fieldName) where T : class
    {
        if (obj == null) return null;
        var f = obj.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public);
        if (f == null) return null;
        return f.GetValue(obj) as T;
    }

    static string ResolveFolderPath(SaveTarget target, string custom)
    {
        switch (target)
        {
            case SaveTarget.Desktop:
                try { return Environment.GetFolderPath(Environment.SpecialFolder.Desktop); }
                catch { return Application.persistentDataPath; }
            case SaveTarget.CustomFolder:
                if (!string.IsNullOrWhiteSpace(custom)) return custom;
                return Application.persistentDataPath;
            default:
                return Application.persistentDataPath;
        }
    }

    static void SafeEnsureDirectory(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        try
        {
            if (!Directory.Exists(folder))
                Directory.CreateDirectory(folder);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[DataLogger] Could not ensure folder '{folder}': {e.Message}");
        }
    }

    static float Round3(float x) => Mathf.Round(x * 1000f) / 1000f;

    static string Sanitize(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace(",", " ").Replace("\n", " ").Replace("\r", " ");
    }

    static string FloatOrBlank(float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) return "";
        return v.ToString("0.###");
    }

    static int ReadInt(MonoBehaviour obj, FieldInfo fi, int defaultValue)
    {
        if (obj == null || fi == null) return defaultValue;
        try { object v = fi.GetValue(obj); if (v is int i) return i; } catch { }
        return defaultValue;
    }

    static bool ReadBool(MonoBehaviour obj, FieldInfo fi, bool defaultValue)
    {
        if (obj == null || fi == null) return defaultValue;
        try { object v = fi.GetValue(obj); if (v is bool b) return b; } catch { }
        return defaultValue;
    }

    static float ReadFloat(MonoBehaviour obj, FieldInfo fi, float defaultValue)
    {
        if (obj == null || fi == null) return defaultValue;
        try
        {
            object v = fi.GetValue(obj);
            if (v is float f) return f;
            if (v is int i) return i;
            if (v is double d) return (float)d;
        }
        catch { }
        return defaultValue;
    }

    static string ReadString(MonoBehaviour obj, FieldInfo fi, string defaultValue)
    {
        if (obj == null || fi == null) return defaultValue;
        try { object v = fi.GetValue(obj); if (v is string s) return s; } catch { }
        return defaultValue;
    }
}
