using System;
using System.Text;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Extensions.ManagedClient;
using MQTTnet.Protocol;
using UnityEngine;

namespace KSPEVU.Mqtt
{
    /// <summary>
    /// Owns the MQTT connection to the broker for KSPEVU's notification
    /// traffic (ready messages + bridge heartbeat). Mirrors KSPBridge's
    /// MqttBridge: wraps <see cref="IManagedMqttClient"/> so MQTTnet
    /// handles reconnect, outbound queue, and LWT registration; we only
    /// enqueue messages from the Unity main thread and let the managed
    /// client drain them on its own worker.
    /// </summary>
    public class MqttBridge : IDisposable
    {
        // Sub-topic suffix for bridge liveness. Underscore prefix keeps
        // it visually distinct from real model-ready messages and makes
        // "#" subscribers sort meta topics separately.
        private const string StatusSubTopic = "_bridge/status";

        // Reconnect backoff. Forgiving enough not to hammer a down
        // broker, responsive enough for quick recovery after blips.
        private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

        // Keep-alive short so the broker notices an unclean disconnect
        // (game crash, force-quit) within ~7-8 s and fires our LWT.
        private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(5);

        // Hard deadline on Dispose() so Unity shutdown isn't held up
        // by a stuck MQTT stop. See Dispose() for details.
        private static readonly TimeSpan ShutdownBudget = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan FlushBudget = TimeSpan.FromMilliseconds(150);

        private readonly Settings _settings;
        private IManagedMqttClient _client;
        private bool _disposed;

        public MqttBridge(Settings settings)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        }

        /// <summary>Full status topic path, e.g. <c>ksp/vessel_model/_bridge/status</c>.</summary>
        public string StatusTopic => $"{_settings.TopicPrefix}/{StatusSubTopic}";

        /// <summary>True once <see cref="Start"/> has succeeded.</summary>
        public bool IsStarted => _client != null && _client.IsStarted;

        /// <summary>True if the underlying client currently has a live broker connection.</summary>
        public bool IsConnected => _client != null && _client.IsConnected;

        /// <summary>
        /// Initialise and start the managed client. Returns immediately;
        /// the client keeps trying to reach the broker in the background
        /// regardless of initial broker reachability.
        /// </summary>
        public void Start()
        {
            if (_client != null)
            {
                Debug.LogWarning($"{KSPEVUPlugin.LogPrefix} MqttBridge.Start called but client already exists");
                return;
            }

            var factory = new MqttFactory();
            _client = factory.CreateManagedMqttClient();

            // LWT: if our TCP connection drops without a clean disconnect
            // (crash, force-quit, network blip), the broker publishes this
            // message on our behalf. Retain=true so any dashboard that
            // subscribes later sees "offline" rather than stale "online".
            byte[] offlinePayload = Encoding.UTF8.GetBytes(BuildStatusPayload(online: false));

            var clientOptions = new MqttClientOptionsBuilder()
                .WithTcpServer(_settings.BrokerHost, _settings.BrokerPort)
                .WithClientId(_settings.ClientId)
                .WithCleanSession(true)
                .WithKeepAlivePeriod(KeepAlive)
                .WithWillTopic(StatusTopic)
                .WithWillPayload(offlinePayload)
                .WithWillRetain(true)
                .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build();

            var managedOptions = new ManagedMqttClientOptionsBuilder()
                .WithClientOptions(clientOptions)
                .WithAutoReconnectDelay(ReconnectDelay)
                .Build();

            // Lifecycle callbacks run on MQTTnet worker threads; safe to
            // Debug.Log from there but NOT safe to touch Unity APIs.
            _client.ConnectedAsync += e =>
            {
                Debug.Log($"{KSPEVUPlugin.LogPrefix} MQTT connected to {_settings.BrokerHost}:{_settings.BrokerPort}");
                EnqueueStatus(online: true);
                return System.Threading.Tasks.Task.CompletedTask;
            };

            _client.DisconnectedAsync += e =>
            {
                Debug.LogWarning($"{KSPEVUPlugin.LogPrefix} MQTT disconnected: {e.Reason}");
                return System.Threading.Tasks.Task.CompletedTask;
            };

            _client.ConnectingFailedAsync += e =>
            {
                Debug.LogWarning($"{KSPEVUPlugin.LogPrefix} MQTT connect failed: {e.Exception?.Message ?? "unknown"}");
                return System.Threading.Tasks.Task.CompletedTask;
            };

            try
            {
                _client.StartAsync(managedOptions).GetAwaiter().GetResult();
                Debug.Log($"{KSPEVUPlugin.LogPrefix} MQTT bridge started, target = {_settings.BrokerHost}:{_settings.BrokerPort}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"{KSPEVUPlugin.LogPrefix} MQTT bridge failed to start: {ex.Message}");
            }
        }

        /// <summary>
        /// Publish an "online" heartbeat. Called periodically from the
        /// Unity main thread; fire-and-forget, never blocks on the network.
        /// </summary>
        public void PublishHeartbeat()
        {
            EnqueueStatus(online: true);
        }

        /// <summary>
        /// Publish an arbitrary JSON payload on a topic under the configured
        /// prefix. Used for future ready-notification publishes — safe to
        /// call even before <see cref="Start"/> has connected (message gets
        /// queued by the managed client).
        /// </summary>
        public void Publish(string subTopic, string jsonPayload, bool retain = false)
        {
            if (_client == null) return;

            string fullTopic = $"{_settings.TopicPrefix}/{subTopic}";
            var msg = new MqttApplicationMessageBuilder()
                .WithTopic(fullTopic)
                .WithPayload(Encoding.UTF8.GetBytes(jsonPayload))
                .WithRetainFlag(retain)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build();

            _ = _client.EnqueueAsync(msg);
        }

        // Compact hand-rolled JSON to avoid pulling in a JSON dependency
        // just for this three-field status payload.
        private string BuildStatusPayload(bool online)
        {
            long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string onlineStr = online ? "true" : "false";
            return $"{{\"online\":{onlineStr},\"version\":\"{KSPEVUPlugin.Version}\",\"ts\":{ts}}}";
        }

        // Build and enqueue a retained status message. Called on connect,
        // on heartbeat tick, and at clean shutdown.
        private void EnqueueStatus(bool online)
        {
            if (_client == null) return;

            var msg = new MqttApplicationMessageBuilder()
                .WithTopic(StatusTopic)
                .WithPayload(Encoding.UTF8.GetBytes(BuildStatusPayload(online)))
                .WithRetainFlag(true)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build();

            _ = _client.EnqueueAsync(msg);
        }

        /// <summary>
        /// Graceful shutdown. Enqueue a final offline status, give it a
        /// brief flush window, then stop the managed client with a hard
        /// time budget. Over-budget shutdowns fall back to the broker's
        /// LWT within one keep-alive interval. Idempotent.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_client == null) return;

            var client = _client;
            _client = null;

            try
            {
                EnqueueStatus(online: false);

                var stopTask = System.Threading.Tasks.Task.Run(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(FlushBudget).ConfigureAwait(false);
                    await client.StopAsync().ConfigureAwait(false);
                });

                if (stopTask.Wait(ShutdownBudget))
                {
                    Debug.Log($"{KSPEVUPlugin.LogPrefix} MQTT bridge stopped cleanly");
                }
                else
                {
                    Debug.LogWarning(
                        $"{KSPEVUPlugin.LogPrefix} MQTT stop exceeded {ShutdownBudget.TotalMilliseconds}ms budget, " +
                        "abandoning clean shutdown (LWT will fire)");
                }
            }
            catch (Exception ex)
            {
                var inner = (ex as AggregateException)?.InnerException ?? ex;
                Debug.LogWarning(
                    $"{KSPEVUPlugin.LogPrefix} error during MQTT shutdown: {inner.GetType().Name}: {inner.Message}");
            }
        }
    }
}
