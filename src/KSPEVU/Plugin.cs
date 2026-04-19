using System.IO;
using KSPEVU.Export;
using KSPEVU.Http;
using KSPEVU.Mqtt;
using UnityEngine;

namespace KSPEVU
{
    /// <summary>
    /// KSPEVU entry point.
    ///
    /// Startup.Instantly + once:true + DontDestroyOnLoad — one
    /// instance created early in KSP's startup, survives scene
    /// transitions. Work is event-driven (vessel changes) so idling
    /// through scenes we don't care about is essentially free.
    ///
    /// v0.5 wires together:
    ///   - MqttBridge   — broker connection + heartbeat
    ///   - ModelServer  — HttpListener serving Cache/ + viewer/
    ///   - VesselExporter — hooks GameEvents, computes hash,
    ///                      exports glTF on change, publishes ready
    /// </summary>
    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public class KSPEVUPlugin : MonoBehaviour
    {
        /// <summary>Human-readable plugin version.</summary>
        public const string Version = "0.9.4-caps-scoped";

        /// <summary>Prefix on every log line for easy grepping.</summary>
        public const string LogPrefix = "[KSPEVU]";

        private const float HeartbeatSeconds = 5f;

        private Settings _settings;
        private MqttBridge _bridge;
        private ModelServer _server;
        private VesselExporter _exporter;

        public void Awake()
        {
            DontDestroyOnLoad(this);
            Debug.Log($"{LogPrefix} plugin loaded, version {Version}");
        }

        public void Start()
        {
            _settings = Settings.Load();
            Debug.Log(
                $"{LogPrefix} broker = {_settings.BrokerHost}:{_settings.BrokerPort}, " +
                $"prefix = {_settings.TopicPrefix}, client_id = {_settings.ClientId}, " +
                $"http_port = {_settings.HttpPort}, cache_dir = {_settings.CacheDir}");

            // MQTT first — the other components may publish through it
            // on startup (cache-hit fast-paths, etc.).
            _bridge = new MqttBridge(_settings);
            _bridge.Start();

            // HTTP server serves the cache folder plus the viewer
            // assets. Viewer folder lives alongside Plugins/ in
            // GameData/KSPEVU/, peer to the plugin DLL.
            string dllDir = Path.GetDirectoryName(
                System.Reflection.Assembly.GetExecutingAssembly().Location) ?? "";
            string pluginRoot = Path.GetDirectoryName(dllDir) ?? dllDir;
            string viewerDir = Path.Combine(pluginRoot, "viewer");
            _server = new ModelServer(_settings.HttpPort, _settings.CacheDir, viewerDir);
            _server.Start();

            // Vessel exporter — hooks GameEvents.onVesselChange /
            // onVesselWasModified. Publishes via the same bridge.
            // Pass `this` so the exporter can schedule deferred
            // snapshots via StartCoroutine — needed because part
            // models aren't always instantiated by the time
            // onVesselChange fires.
            _exporter = new VesselExporter(_settings, _bridge, this);
            _exporter.Hook();

            InvokeRepeating(nameof(HeartbeatTick), HeartbeatSeconds, HeartbeatSeconds);
        }

        private void HeartbeatTick()
        {
            _bridge?.PublishHeartbeat();
        }

        public void OnDestroy()
        {
            Debug.Log($"{LogPrefix} plugin shutting down");
            CancelInvoke(nameof(HeartbeatTick));
            _exporter?.Dispose();
            _exporter = null;
            _server?.Dispose();
            _server = null;
            _bridge?.Dispose();
            _bridge = null;
        }
    }
}
