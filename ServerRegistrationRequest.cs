using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Net;
using Newtonsoft.Json;

namespace CachedTTSRelay {
    public class ServerRegistrationRequest {
        private static readonly Lazy<string> AIDataProxyHost = new Lazy<string>(LoadAIDataProxyHost);
        private string _publicHostAddress = "";
        private string _port = "5670";
        private string _region = "";
        private string _alias = "";
        private string _aiDataProxyLocalIp = "";
        private string _uniqueIdentifier = "";
        private bool _getNearestIp;
        private long _lastResponse;
        private Vector2 _hardwareRegionLocation = new Vector2(); 
        public string PublicHostAddress { get => _publicHostAddress; set => _publicHostAddress = value; }
        public string Port { get => _port; set => _port = value; }
        public string Region { get => _region; set => _region = value; }
        public string Alias { get => _alias; set => _alias = value; }
        /// <summary>Optional local IP address for connecting to AIDataProxy endpoints.</summary>
        public string AIDataProxyLocalIp { get => _aiDataProxyLocalIp; set => _aiDataProxyLocalIp = value; }
        // This is a local runtime setting, not part of server registration data.
        public bool ShouldSerializeAIDataProxyLocalIp() => false;
        public string UniqueIdentifier { get => _uniqueIdentifier; set => _uniqueIdentifier = value; }
        public long LastResponse { get => _lastResponse; set => _lastResponse = value; }
        public bool GetNearestIp { get => _getNearestIp; set => _getNearestIp = value; }
        public Vector2 HardwareRegionLocation { get => _hardwareRegionLocation; set => _hardwareRegionLocation = value; }

        public static string GetAIDataProxyEndpoint(int port) {
            return new UriBuilder(Uri.UriSchemeHttp, AIDataProxyHost.Value, port).Uri.GetLeftPart(UriPartial.Authority);
        }

        private static string LoadAIDataProxyHost() {
            const string defaultHost = "ai.hubujubu.com";
            string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");

            if (File.Exists(configPath)) {
                try {
                    var config = JsonConvert.DeserializeObject<ServerRegistrationRequest>(File.ReadAllText(configPath));
                    if (!string.IsNullOrWhiteSpace(config?.AIDataProxyLocalIp)) {
                        if (IPAddress.TryParse(config.AIDataProxyLocalIp.Trim(), out var ipAddress)) {
                            return ipAddress.ToString();
                        } else {
                            Console.WriteLine("Ignoring invalid AIDataProxyLocalIp in config.json; using ai.hubujubu.com.");
                        }
                    }
                } catch (Exception ex) {
                    Console.WriteLine($"Could not read AIDataProxyLocalIp from config.json: {ex.Message}");
                }
            }

            return defaultHost;
        }
    }
}
