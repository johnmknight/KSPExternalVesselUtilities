using System;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace KSPEVU
{
    /// <summary>
    /// Plugin settings loaded from <c>GameData/KSPEVU/Settings.cfg</c>.
    /// Same forgiving pattern as KSPBridge's loader: any missing file,
    /// missing root node, or missing field falls back to the baked-in
    /// default rather than throwing. A misconfigured settings file
    /// should never prevent the plugin from loading.
    /// </summary>
    public class Settings
    {
        // ─── MQTT broker (notification channel) ────────────────────
        /// <summary>Hostname or IP of the MQTT broker.</summary>
        public string BrokerHost { get; set; } = "appserv1.local";

        /// <summary>MQTT TCP port (not WebSocket).</summary>
        public int BrokerPort { get; set; } = 1883;

        /// <summary>
        /// Topic prefix for all KSPEVU-published topics. The ready
        /// notification publishes to <c>{prefix}/ready</c>.
        /// </summary>
        public string TopicPrefix { get; set; } = "ksp/vessel_model";

        /// <summary>MQTT client identifier; must be unique on the broker.</summary>
        public string ClientId { get; set; } = "kspevu";

        // ─── In-plugin HTTP server ─────────────────────────────────
        /// <summary>
        /// TCP port for the bundled HttpListener. Serves the Cache
        /// folder and the viewer assets.
        /// </summary>
        public int HttpPort { get; set; } = 8090;

        /// <summary>
        /// Hostname used to construct the public URL advertised on
        /// MQTT. Empty = auto-detect from <see cref="System.Net.Dns.GetHostName"/>.
        /// </summary>
        public string HttpPublicHost { get; set; } = "";

        // ─── Cache ────────────────────────────────────────────────
        /// <summary>
        /// Directory for exported glTFs and the index.json mapping.
        /// Empty = default to <c>GameData/KSPEVU/Cache/</c>.
        /// </summary>
        public string CacheDir { get; set; } = "";

        /// <summary>
        /// Locate, parse, and return Settings.cfg. On any failure path
        /// the caller still receives a fully-defaulted Settings object.
        /// </summary>
        public static Settings Load()
        {
            var s = new Settings();

            // DLL lives at GameData/KSPEVU/Plugins/KSPEVU.dll,
            // so Settings.cfg is one directory up.
            string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
            string configPath = Path.Combine(Path.GetDirectoryName(dllDir) ?? dllDir, "Settings.cfg");

            if (!File.Exists(configPath))
            {
                Debug.LogWarning(
                    $"{KSPEVUPlugin.LogPrefix} Settings.cfg not found at " +
                    $"'{configPath}', using built-in defaults");
                ResolveDefaults(s, dllDir);
                return s;
            }

            try
            {
                ConfigNode root = ConfigNode.Load(configPath);
                if (root == null)
                {
                    Debug.LogWarning(
                        $"{KSPEVUPlugin.LogPrefix} ConfigNode.Load returned null " +
                        $"for '{configPath}', using defaults");
                    ResolveDefaults(s, dllDir);
                    return s;
                }

                ConfigNode node = root.GetNode("KSPEVU") ?? root;

                if (node.HasValue("broker_host"))      s.BrokerHost      = node.GetValue("broker_host");
                if (node.HasValue("broker_port") &&
                    int.TryParse(node.GetValue("broker_port"), out int bp)) s.BrokerPort = bp;
                if (node.HasValue("topic_prefix"))     s.TopicPrefix     = node.GetValue("topic_prefix");
                if (node.HasValue("client_id"))        s.ClientId        = node.GetValue("client_id");
                if (node.HasValue("http_port") &&
                    int.TryParse(node.GetValue("http_port"), out int hp))  s.HttpPort   = hp;
                if (node.HasValue("http_public_host")) s.HttpPublicHost  = node.GetValue("http_public_host");
                if (node.HasValue("cache_dir"))        s.CacheDir        = node.GetValue("cache_dir");
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVUPlugin.LogPrefix} failed to parse Settings.cfg " +
                    $"at '{configPath}': {ex.Message}");
            }

            ResolveDefaults(s, dllDir);
            return s;
        }

        /// <summary>
        /// Fill in empty-string fields with sensible computed defaults.
        /// Kept separate from the .cfg load path so the same default
        /// logic runs whether we loaded a file or not.
        /// </summary>
        private static void ResolveDefaults(Settings s, string dllDir)
        {
            if (string.IsNullOrEmpty(s.CacheDir))
            {
                // Default cache alongside the plugin — GameData/KSPEVU/Cache/.
                string baseDir = Path.GetDirectoryName(dllDir) ?? dllDir;
                s.CacheDir = Path.Combine(baseDir, "Cache");
            }

            if (string.IsNullOrEmpty(s.HttpPublicHost))
            {
                try
                {
                    s.HttpPublicHost = System.Net.Dns.GetHostName();
                }
                catch
                {
                    // Fallback if DNS resolution explodes (containers, etc.)
                    s.HttpPublicHost = "localhost";
                }
            }
        }
    }
}
