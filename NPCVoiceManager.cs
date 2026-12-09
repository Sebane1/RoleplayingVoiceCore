using CachedTTSRelay;
using ElevenLabs.Voices;
using NAudio.Wave;
using Newtonsoft.Json;
using RoleplayingMediaCore.AudioRecycler;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;

namespace RoleplayingVoiceCore
{
    public class NPCVoiceManager
    {
        private const string PrimaryRelayAlias = "Primary Relay (CA)";
        private const string PrimaryRelayServer = "http://ai.hubujubu.com:5671";
        private const string ArtemisRelayServer = "http://ai.hubujubu.com:5671";
        private static readonly TimeSpan VoiceRequestTimeout = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan ClosestRelayFailureCooldown = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan RelayCircuitBreakerCooldown = TimeSpan.FromSeconds(30);
        private const int RelayCircuitBreakerFailureThreshold = 3;
        private static readonly string _debugLogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "npc_voice_debug.log");
        private static void DebugLog(string msg)
        {
            try { File.AppendAllText(_debugLogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\n"); } catch { }
        }
        private Dictionary<string, string> _characterToVoicePairing = new Dictionary<string, string>();
        private Dictionary<string, VoiceLinePriority> _characterToCacheType = new Dictionary<string, VoiceLinePriority>();
        private string _cacheLocation;
        private CharacterVoices _characterVoices = new CharacterVoices();

        private CharacterVoices _characterVoicesMasterList = new CharacterVoices();
        private string _cachePath = "";
        private string _editorCacheLocation = "";
        private string _versionIdentifier;
        private string _customRelayServer;
        private string _port = "5671";
        private string _closestServerAlias;
        private string _currentServerAlias;
        Stopwatch cacheTimer = new Stopwatch();
        Stopwatch cacheSaveTimer = new Stopwatch();
        private bool _cacheLoaded;
        private bool alreadySaving;
        private DateTime _closestRelayBlockedUntilUtc = DateTime.MinValue;
        private bool _closestRelayRefreshInProgress;
        private readonly object _relayCircuitLock = new object();
        private int _consecutiveRelayFailures;
        private DateTime _relayCircuitOpenUntilUtc = DateTime.MinValue;
        private bool _isServer = false;

        public event EventHandler OnMasterListAcquired;
        public string CustomRelayServer { get => _customRelayServer; set => _customRelayServer = value; }
        public string Port { get => _port; set => _port = value; }
        public string CurrentServerAlias { get => _currentServerAlias; set => _currentServerAlias = value; }
        public CharacterVoices CharacterVoices { get => _characterVoices; }
        public CharacterVoices CharacterVoicesMasterList { get => _characterVoicesMasterList; set => _characterVoicesMasterList = value; }

        public NPCVoiceManager(Dictionary<string, string> characterToVoicePairing, Dictionary<string, VoiceLinePriority> characterToCacheType,
            string cacheLocation, string version, bool isAServer)
        {
            _characterToVoicePairing = characterToVoicePairing;
            _characterToCacheType = characterToCacheType;
            _cacheLocation = cacheLocation;
            _versionIdentifier = version;
            _isServer = isAServer;
            RefreshCache(cacheLocation);
            cacheTimer.Start();
            cacheSaveTimer.Start();
            if (!isAServer)
            {
                GetCloserServerHost();
                GetVoiceLineMasterList();
            }
        }
        public void GetCloserServerHost()
        {
            if (_closestRelayRefreshInProgress)
            {
                return;
            }
            _closestRelayRefreshInProgress = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    await GetCloserServerHostAsync();
                }
                finally
                {
                    _closestRelayRefreshInProgress = false;
                }
            });
        }
        private async Task GetCloserServerHostAsync()
        {
            try
            {
                Console.WriteLine("Aquiring Nearest Server");
                ClientRegistrationRequest clientRegistrationRequest = new ClientRegistrationRequest();
                using (HttpClient httpClient = new HttpClient())
                {
                    httpClient.BaseAddress = new Uri("http://ai.hubujubu.com:5677");
                    httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    httpClient.Timeout = new TimeSpan(0, 6, 0);
                    var post = await httpClient.PostAsync(httpClient.BaseAddress, new StringContent(JsonConvert.SerializeObject(clientRegistrationRequest)));
                    if (post.StatusCode == HttpStatusCode.OK)
                    {
                        string value = await post.Content.ReadAsStringAsync();
                        ServerRegistrationRequest response = JsonConvert.DeserializeObject<ServerRegistrationRequest>(value);
                        _customRelayServer = response.PublicHostAddress;
                        _port = response.Port;
                        _closestServerAlias = response.Alias;
                        _currentServerAlias = response.Alias;
                    }
                }
            }
            catch (Exception ex)
            {
                DebugLog("[GetCloserServerHost] Failed to acquire nearest relay: " + ex.Message);
            }
        }
        private string GetPrimaryRelayServer()
        {
            return _isServer || Environment.MachineName == "ARTEMISDIALOGUE" ? ArtemisRelayServer : PrimaryRelayServer;
        }
        //private bool ShouldUseClosestRelay()
        //{
        //    // Keep the closest-relay preference enabled, but skip it while a recent request failure is cooling down.
        //    return _useCustomRelayServer
        //        && useClosestRelay
        //        && DateTime.UtcNow >= _closestRelayBlockedUntilUtc;
        //}

        private void MarkClosestRelayUnavailable(string reason)
        {
            // Keep the user's "closest relay" preference, but avoid hammering a relay that just timed out.
            _closestRelayBlockedUntilUtc = DateTime.UtcNow.Add(ClosestRelayFailureCooldown);
            _currentServerAlias = PrimaryRelayAlias;
            DebugLog($"[GetCharacterAudio] Closest relay unavailable; using primary relay for {ClosestRelayFailureCooldown.TotalMinutes:0} minutes. Reason: {reason}");
            GetCloserServerHost();
        }
        private static bool IsCallerCancellation(CancellationToken cancellationToken)
        {
            return cancellationToken.CanBeCanceled && cancellationToken.IsCancellationRequested;
        }
        private static bool IsRetryableRelayException(Exception ex)
        {
            return ex is TaskCanceledException
                || ex is OperationCanceledException
                || ex is TimeoutException
                || ex is HttpRequestException
                || ex is IOException;
        }
        private static string DescribeRelayException(Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
        private static bool IsTransientRelayStatus(HttpStatusCode statusCode)
        {
            // Only fail over for transport-style failures; application responses should stay with the selected relay.
            return statusCode == HttpStatusCode.RequestTimeout
                || statusCode == HttpStatusCode.BadGateway
                || statusCode == HttpStatusCode.ServiceUnavailable
                || statusCode == HttpStatusCode.GatewayTimeout;
        }
        private bool IsRelayCircuitOpen()
        {
            lock (_relayCircuitLock)
            {
                return DateTime.UtcNow < _relayCircuitOpenUntilUtc;
            }
        }
        private void RecordRelaySuccess()
        {
            lock (_relayCircuitLock)
            {
                _consecutiveRelayFailures = 0;
                _relayCircuitOpenUntilUtc = DateTime.MinValue;
            }
        }
        private void RecordRelayFailure(string reason)
        {
            lock (_relayCircuitLock)
            {
                _consecutiveRelayFailures++;
                DebugLog($"[GetCharacterAudio] Relay request failed ({_consecutiveRelayFailures}/{RelayCircuitBreakerFailureThreshold}): {reason}");
                if (_consecutiveRelayFailures >= RelayCircuitBreakerFailureThreshold)
                {
                    // When relays are repeatedly stalling, stop queuing new uncached
                    // dialogue briefly. New dialogue can still play from cache, and
                    // the next uncached line will retry after the cooldown.
                    _relayCircuitOpenUntilUtc = DateTime.UtcNow.Add(RelayCircuitBreakerCooldown);
                    _consecutiveRelayFailures = 0;
                    _closestRelayBlockedUntilUtc = DateTime.UtcNow.Add(ClosestRelayFailureCooldown);
                    _currentServerAlias = PrimaryRelayAlias;
                    DebugLog($"[GetCharacterAudio] Relay circuit opened for {RelayCircuitBreakerCooldown.TotalSeconds:0} seconds after repeated failures.");
                    GetCloserServerHost();
                }
            }
        }
        private void RefreshCache(string cacheLocation)
        {
            if (!string.IsNullOrEmpty(cacheLocation))
            {
                _cachePath = Path.Combine(cacheLocation, "NPC Dialogue Cache\\");
                _editorCacheLocation = Path.Combine(cacheLocation, "NPC Dialogue Editor\\");
                Directory.CreateDirectory(_cachePath);
                Directory.CreateDirectory(_editorCacheLocation);
                string cacheFile = Path.Combine(_cachePath, "cacheIndex.json");
                string cacheFileBackup = Path.Combine(_cachePath, "cacheIndex_backup.json");
                if (File.Exists(cacheFile))
                {
                    try
                    {
                        _characterVoices = JsonConvert.DeserializeObject<CharacterVoices>(File.ReadAllText(cacheFile));
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine(e);
                        if (File.Exists(cacheFileBackup))
                        {
                            try
                            {
                                _characterVoices = JsonConvert.DeserializeObject<CharacterVoices>(File.ReadAllText(cacheFileBackup));
                            }
                            catch
                            {

                            }
                        }
                    }
                }
            }
            _cacheLoaded = true;
        }
        public void GetVoiceLineMasterList()
        {
            Task.Run(async () =>
            {
                try
                {
                    string currentRelayServer = "http://ai.hubujubu.com:5684";
                    MemoryStream memoryStream = new MemoryStream();
                    InformationRequest informationRequest = new InformationRequest();
                    informationRequest.InformationRequestType = InformationRequestType.GetVoiceLineList;
                    using (HttpClient httpClient = new HttpClient())
                    {
                        httpClient.BaseAddress = new Uri(currentRelayServer);
                        //httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                        httpClient.Timeout = new TimeSpan(0, 6, 0);
                        string requestJson = JsonConvert.SerializeObject(informationRequest);
                        using (BinaryWriter streamWriter = new BinaryWriter(memoryStream))
                        {
                            streamWriter.Write(requestJson);
                            memoryStream.Position = 0;
                            var post = await httpClient.PostAsync(httpClient.BaseAddress, new StreamContent(memoryStream));
                            if (post.StatusCode == HttpStatusCode.OK)
                            {
                                var result = await post.Content.ReadAsStringAsync();
                                _characterVoicesMasterList = JsonConvert.DeserializeObject<CharacterVoices>(result);
                                OnMasterListAcquired?.Invoke(this, EventArgs.Empty);
                            }
                        }
                    }
                }
                catch
                {
                }
            });
        }

        public int GetFileCountForCharacter(string characterName)
        {
            string path = Path.Combine(_editorCacheLocation, characterName);
            if (Directory.Exists(path))
            {
                return Directory.EnumerateFiles(path).Count();
            }
            return 0;
        }

        public async Task<bool> UploadCharacterVoicePack(string characterName)
        {
            string currentRelayServer = "http://ai.hubujubu.com:5684";
            string path = Path.Combine(_editorCacheLocation, characterName);
            string zipPath = path + ".zip";
            if (File.Exists(zipPath))
            {
                File.Delete(zipPath);
            }
            ZipFile.CreateFromDirectory(path, path + ".zip");
            InformationRequest informationRequest = new InformationRequest();
            informationRequest.Name = characterName + "_" + NPCVoiceManager.CreateMD5(Environment.MachineName);
            informationRequest.InformationRequestType = InformationRequestType.UploadVoiceLines;
            string json = JsonConvert.SerializeObject(informationRequest);
            MemoryStream stream = new MemoryStream();
            BinaryWriter binaryWriter = new BinaryWriter(stream);
            binaryWriter.Write(json);
            stream.Write(await File.ReadAllBytesAsync(zipPath));
            using (HttpClient httpClient = new HttpClient())
            {
                httpClient.BaseAddress = new Uri(currentRelayServer);
                //httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                httpClient.Timeout = new TimeSpan(0, 6, 0);
                stream.Position = 0;
                var post = await httpClient.PostAsync(httpClient.BaseAddress, new StreamContent(stream));
                if (post.StatusCode == HttpStatusCode.OK)
                {
                    return true;
                }
            }
            return false;
        }

        public enum VoiceModel
        {
            Quality,
            Speed,
            Cheap,
        }
        public async Task<bool> VerifyServer(string hostname, string port)
        {
            string currentRelayServer = "http://" + hostname + ":" + port;
            try
            {
                MemoryStream memoryStream = new MemoryStream();
                ProxiedVoiceRequest proxiedVoiceRequest = new ProxiedVoiceRequest()
                {
                    Voice = "Bella",
                    Text = "Test",
                    RawText = "",
                    UnfilteredText = "",
                    Model = "cheap",
                    Character = "Test",
                    AggressiveCache = false,
                    RedoLine = false,
                    ExtraJsonData = "",
                    Override = false,
                    VersionIdentifier = "",
                    UseMuteList = false,
                    VoiceLinePriority = VoiceLinePriority.None
                };
                using (HttpClient httpClient = new HttpClient())
                {
                    httpClient.BaseAddress = new Uri(currentRelayServer);
                    httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    httpClient.Timeout = new TimeSpan(0, 6, 0);
                    var post = await httpClient.PostAsync(httpClient.BaseAddress, new StringContent(JsonConvert.SerializeObject(proxiedVoiceRequest)));
                    if (post.StatusCode == HttpStatusCode.OK)
                    {
                        var result = await post.Content.ReadAsStreamAsync();
                        await result.CopyToAsync(memoryStream);
                        await result.FlushAsync();
                        if (memoryStream.Length > 0)
                        {
                            await memoryStream.DisposeAsync();
                            return true;
                        }
                    }
                }
                memoryStream.Position = 0;
            }
            catch
            {
                return false;
            }
            return false;
        }

        public async void AddCharacterAudio(Stream inputStream, string text, string character)
        {
            string voiceEngine = "Real";
            bool succeeded = false;
            string characterGendered = character;
            try
            {
                if (_cacheLoaded)
                {
                    if (!string.IsNullOrEmpty(_editorCacheLocation))
                    {
                        if (!_characterVoices.VoiceCatalogue.ContainsKey(characterGendered))
                        {
                            _characterVoices.VoiceCatalogue[characterGendered] = new Dictionary<string, string>();
                        }
                        if (!_characterVoices.VoiceEngine.ContainsKey(characterGendered))
                        {
                            _characterVoices.VoiceEngine[characterGendered] = new Dictionary<string, string>();
                        }
                        if (inputStream.Length > 0)
                        {
                            string relativeFolderPath = characterGendered + "\\";
                            string filePath = relativeFolderPath + CreateMD5(characterGendered + text) + ".mp3";
                            _characterVoices.VoiceEngine[characterGendered][text] = voiceEngine;
                            if (_characterVoices.VoiceCatalogue[characterGendered].ContainsKey(text))
                            {
                                File.Delete(Path.Combine(_editorCacheLocation, _characterVoices.VoiceCatalogue[characterGendered][text]));
                            }
                            _characterVoices.VoiceCatalogue[characterGendered][text] = filePath;
                            Directory.CreateDirectory(Path.Combine(_editorCacheLocation, relativeFolderPath));
                            using (FileStream stream = new FileStream(Path.Combine(_editorCacheLocation, filePath), FileMode.Create, FileAccess.Write, FileShare.Write))
                            {
                                await inputStream.CopyToAsync(stream);
                                await inputStream.FlushAsync();
                            }
                        }
                    }
                }
            }
            catch
            {

            }
        }
        public string VoicelinePath(string text, string character)
        {
            string characterGendered = character;
            string relativeFolderPath = characterGendered + "\\";
            string filePath = Path.Combine(_editorCacheLocation, relativeFolderPath + CreateMD5(characterGendered + text) + ".mp3");
            return filePath;
        }
        public async Task<Tuple<bool, string>> GetCharacterAudio(Stream outputStream, string text, string originalValue, string rawText, string character,
            bool gender, string backupVoice = "", bool aggressiveCache = false, VoiceModel voiceModel = VoiceModel.Speed, string extraJson = "",
            bool redoLine = false, bool overrideGeneration = false, bool useMuteList = false, VoiceLinePriority overrideVoiceLinePriority = VoiceLinePriority.None,
            bool ignoreRefreshCache = false, HttpListenerResponse resp = null, CancellationToken cancellationToken = default,
            Action<WaveStream> streamingPlaybackCallback = null)
        {
            string primaryRelayServer = GetPrimaryRelayServer();
            string currentRelayServer = primaryRelayServer;
            bool usingClosestRelay = false;
            bool recoverLineType = false;
            bool isServerRequest = resp != null;
            string characterGendered = character + (gender ? "_0" : "_1");
            //if (ShouldUseClosestRelay())
            //{
            //    currentRelayServer = "http://" + _customRelayServer + ":" + _port;
            //    _currentServerAlias = _closestServerAlias;
            //    usingClosestRelay = true;
            //}
            //else
            //{
                _currentServerAlias = PrimaryRelayAlias;
            //}
            string voiceEngine = "";
            bool succeeded = false;
            DebugLog($"[GetCharacterAudio] START char='{character}' gendered='{characterGendered}' cacheLoaded={_cacheLoaded} cachePath='{_cachePath}' server='{currentRelayServer}'");
            if (_cacheLoaded)
            {
                try
                {
                    string characterVoice = "none";
                    foreach (var pair in _characterToVoicePairing)
                    {
                        if (character.StartsWith(pair.Key) || character.EndsWith(pair.Key))
                        {
                            characterVoice = pair.Key;
                            break;
                        }
                    }
                    VoiceLinePriority voiceLinePriority = VoiceLinePriority.None;
                    if (_characterToCacheType.ContainsKey(character))
                    {
                        voiceLinePriority = _characterToCacheType[character];
                    }

                    var task = async () =>
                    {
                        string relativeFolderPath = characterGendered + "\\";
                        string filePath = Path.Combine(_cachePath, relativeFolderPath + CreateMD5(characterGendered + text) + ".mp3");
                        if (File.Exists(filePath))
                        {
                            if (new FileInfo(filePath).Length == 0)
                            {
                                try { File.Delete(filePath); } catch { }
                            }
                            else
                            {
                                try
                                {
                                    voiceEngine = "Cached";
                                    if (resp != null && !recoverLineType)
                                    {
                                        resp.StatusCode = (int)HttpStatusCode.OK;
                                        resp.StatusDescription = voiceEngine;
                                    }
                                    FileStream file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                                    await file.CopyToAsync(outputStream, cancellationToken);
                                    succeeded = true;
                                    recoverLineType = true;
                                    if (resp != null)
                                    {
                                        resp.Close();
                                    }
                                }
                                catch
                                {
                                }
                            }
                        }
                    };

                    if (!string.IsNullOrEmpty(_cachePath))
                    {
                        if (_characterVoices.VoiceCatalogue.ContainsKey(characterGendered) && !redoLine)
                        {
                            if (_characterVoices.VoiceCatalogue[characterGendered].ContainsKey(text))
                            {
                                string relativePath = _characterVoices.VoiceCatalogue[characterGendered][text];
                                bool needsRefreshing = false;
                                if (!ignoreRefreshCache)
                                {
                                    bool hasVoiceEngine = _characterVoices.VoiceEngine.ContainsKey(characterGendered)
                                        && _characterVoices.VoiceEngine[characterGendered].ContainsKey(text);
                                    if (voiceLinePriority != VoiceLinePriority.None && hasVoiceEngine)
                                    {
                                        needsRefreshing = _characterVoices.VoiceEngine[characterGendered][text] != voiceLinePriority.ToString();
                                    }
                                    if (overrideVoiceLinePriority != VoiceLinePriority.None && hasVoiceEngine)
                                    {
                                        needsRefreshing = _characterVoices.VoiceEngine[characterGendered][text] != overrideVoiceLinePriority.ToString();
                                    }
                                    if (voiceLinePriority == VoiceLinePriority.Ignore)
                                    {
                                        needsRefreshing = true;
                                    }
                                    if (!hasVoiceEngine)
                                    {
                                        if (!_characterVoices.VoiceEngine.ContainsKey(characterGendered))
                                            _characterVoices.VoiceEngine[characterGendered] = new Dictionary<string, string>();
                                        _characterVoices.VoiceEngine[characterGendered][text] = "Cached";
                                    }
                                }
                                string fullPath = Path.Combine(_cachePath, relativePath);
                                if (File.Exists(fullPath))
                                {
                                    if (new FileInfo(fullPath).Length == 0)
                                    {
                                        needsRefreshing = true;
                                        try { File.Delete(fullPath); } catch { }
                                    }
                                }
                                if (File.Exists(fullPath) && !needsRefreshing)
                                {
                                    voiceEngine = (_characterVoices.VoiceEngine.ContainsKey(characterGendered)
                                        && _characterVoices.VoiceEngine[characterGendered].ContainsKey(text))
                                        ? _characterVoices.VoiceEngine[characterGendered][text] : "Cached";
                                    try
                                    {
                                        if (resp != null && !recoverLineType)
                                        {
                                            resp.StatusCode = (int)HttpStatusCode.OK;
                                            resp.StatusDescription = voiceEngine;
                                        }
                                        FileStream file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                                        await file.CopyToAsync(outputStream, cancellationToken);
                                        succeeded = true;
                                        if (resp != null)
                                        {
                                            resp.Close();
                                        }
                                    }
                                    catch
                                    {
                                        needsRefreshing = true;
                                        File.Delete(fullPath);
                                    }
                                }
                            }
                            else
                            {
                                await task.Invoke();
                            }
                        }
                        else
                        {
                            await task.Invoke();
                        }
                    }
                    DebugLog($"[GetCharacterAudio] After cache check: succeeded={succeeded} recoverLineType={recoverLineType} characterVoice='{characterVoice}'");
                    if (!succeeded || recoverLineType)
                    {
                        if (IsRelayCircuitOpen())
                        {
                            DebugLog($"[GetCharacterAudio] Relay circuit open; skipping uncached request for char='{character}'");
                            return new Tuple<bool, string>(false, "RelayUnavailable");
                        }
                        MemoryStream memoryStream = new MemoryStream();
                        bool streamedToResponse = false;
                        bool streamedToPlayback = false;
                        async Task<(bool Success, HttpStatusCode? StatusCode)> SendVoiceRequestAsync(string relayServer, string requestJson, string requestType, string voiceLogSuffix)
                        {
                            using (HttpClient httpClient = new HttpClient())
                            {
                                httpClient.BaseAddress = new Uri(relayServer);
                                httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                                httpClient.Timeout = VoiceRequestTimeout;
                                DebugLog($"[GetCharacterAudio] {requestType}: Sending to {httpClient.BaseAddress}{voiceLogSuffix}...");
                                using var message = new HttpRequestMessage(HttpMethod.Post, httpClient.BaseAddress)
                                {
                                    Content = new StringContent(requestJson)
                                };
                                using (var post = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
                                {
                                    DebugLog($"[GetCharacterAudio] {requestType}: Response status={post.StatusCode} reason='{post.ReasonPhrase}'");
                                    if (post.StatusCode == HttpStatusCode.OK)
                                    {
                                        using (var result = await post.Content.ReadAsStreamAsync(cancellationToken))
                                        {
                                            voiceEngine = post.ReasonPhrase;
                                            if (resp != null && !recoverLineType)
                                            {
                                                resp.StatusCode = (int)HttpStatusCode.OK;
                                                resp.StatusDescription = voiceEngine;
                                                resp.SendChunked = true;
                                            }
                                            if (!recoverLineType)
                                            {
                                                if (resp?.OutputStream != null)
                                                {
                                                    using var tee = new RelayTeeStream(memoryStream, resp.OutputStream);
                                                    streamedToResponse = true;
                                                    await result.CopyToAsync(tee, 81920, cancellationToken);
                                                    await tee.FlushAsync(cancellationToken);
                                                }
                                                else if (streamingPlaybackCallback != null
                                                    && post.Content.Headers.ContentType?.MediaType?.Equals("audio/mpeg", StringComparison.OrdinalIgnoreCase) == true)
                                                {
                                                    await CopyRelayAudioWithPlaybackAsync(result, memoryStream, waveStream =>
                                                    {
                                                        streamedToPlayback = true;
                                                        streamingPlaybackCallback(waveStream);
                                                    }, cancellationToken);
                                                }
                                                else
                                                {
                                                    await result.CopyToAsync(memoryStream, cancellationToken);
                                                }
                                                memoryStream.Position = 0;
                                            }
                                            succeeded = true;
                                            DebugLog($"[GetCharacterAudio] {requestType}: Success, stream length={memoryStream.Length}");
                                        }
                                        return (true, post.StatusCode);
                                    }
                                    return (false, post.StatusCode);
                                }
                            }
                        }
                        async Task<bool> SendVoiceRequestWithFallbackAsync(ProxiedVoiceRequest request, string requestType, string voiceLogSuffix)
                        {
                            string requestJson = JsonConvert.SerializeObject(request);
                            async Task<bool> TryPrimaryRelayFallbackAsync(string failureReason)
                            {
                                if (streamedToResponse || streamedToPlayback)
                                {
                                    DebugLog($"[GetCharacterAudio] {requestType}: skipping fallback after response playback started.");
                                    return false;
                                }
                                try
                                {
                                    var fallbackAttempt = await SendVoiceRequestAsync(primaryRelayServer, requestJson, requestType, voiceLogSuffix);
                                    if (fallbackAttempt.Success)
                                    {
                                        RecordRelaySuccess();
                                        return true;
                                    }
                                    RecordRelayFailure($"{requestType} fallback after {failureReason} returned {fallbackAttempt.StatusCode?.ToString() ?? "no status"}");
                                    return false;
                                }
                                catch (OperationCanceledException) when (IsCallerCancellation(cancellationToken))
                                {
                                    DebugLog($"[GetCharacterAudio] {requestType}: fallback cancelled by newer dialogue request.");
                                    throw;
                                }
                                catch (Exception ex) when (IsRetryableRelayException(ex))
                                {
                                    // HttpClient timeouts also surface as OperationCanceledException/TaskCanceledException.
                                    // If the caller did not cancel the request, treat it as a relay failure and keep the
                                    // exception out of the outer GetCharacterAudio failure path.
                                    RecordRelayFailure($"{requestType} fallback after {failureReason} failed with {DescribeRelayException(ex)}");
                                    return false;
                                }
                            }
                            try
                            {
                                var attempt = await SendVoiceRequestAsync(currentRelayServer, requestJson, requestType, voiceLogSuffix);
                                if (attempt.Success)
                                {
                                    RecordRelaySuccess();
                                    return true;
                                }
                                if (!usingClosestRelay)
                                {
                                    if (attempt.StatusCode.HasValue && IsTransientRelayStatus(attempt.StatusCode.Value))
                                    {
                                        RecordRelayFailure($"{requestType} returned {attempt.StatusCode.Value}");
                                    }
                                    return false;
                                }
                                if (attempt.StatusCode.HasValue && IsTransientRelayStatus(attempt.StatusCode.Value))
                                {
                                    // A closest relay can be temporarily unhealthy even though the primary relay is fine.
                                    // Retry once on primary so playback can recover without a plugin restart.
                                    MarkClosestRelayUnavailable($"{requestType} returned {attempt.StatusCode.Value}");
                                    return await TryPrimaryRelayFallbackAsync(attempt.StatusCode.Value.ToString());
                                }
                                return false;
                            }
                            catch (OperationCanceledException) when (IsCallerCancellation(cancellationToken))
                            {
                                // The caller moved on to another dialogue line. This is expected
                                // and should not count as a relay outage.
                                DebugLog($"[GetCharacterAudio] {requestType}: cancelled by newer dialogue request.");
                                throw;
                            }
                            catch (Exception ex) when (usingClosestRelay && IsRetryableRelayException(ex))
                            {
                                MarkClosestRelayUnavailable($"{requestType} failed with {DescribeRelayException(ex)}");
                                return await TryPrimaryRelayFallbackAsync(ex.GetType().Name);
                            }
                            catch (Exception ex) when (IsRetryableRelayException(ex))
                            {
                                RecordRelayFailure($"{requestType} failed with {DescribeRelayException(ex)}");
                                return false;
                            }
                        }
                        DebugLog($"[GetCharacterAudio] Has voice pairing for '{characterVoice}': {_characterToVoicePairing.ContainsKey(characterVoice)}");
                        if (_characterToVoicePairing.ContainsKey(characterVoice))
                        {
                            if (voiceLinePriority == VoiceLinePriority.None)
                            {
                                voiceLinePriority = VoiceLinePriority.ETTS;
                            }
                            ProxiedVoiceRequest proxiedVoiceRequest = new ProxiedVoiceRequest()
                            {
                                Voice = _characterToVoicePairing[characterVoice],
                                Text = text,
                                RawText = rawText,
                                UnfilteredText = originalValue,
                                Model = "quality",
                                Character = character,
                                AggressiveCache = aggressiveCache,
                                RedoLine = redoLine,
                                ExtraJsonData = extraJson,
                                Override = overrideGeneration,
                                VersionIdentifier = _versionIdentifier,
                                UseMuteList = useMuteList,
                                VoiceLinePriority = overrideVoiceLinePriority == VoiceLinePriority.None ? voiceLinePriority : overrideVoiceLinePriority
                            };
                            await SendVoiceRequestWithFallbackAsync(proxiedVoiceRequest, "ETTS", "");
                        }
                        else
                        {
                            if (voiceLinePriority == VoiceLinePriority.None)
                            {
                                voiceLinePriority = VoiceLinePriority.Alternative;
                            }
                            ProxiedVoiceRequest ttsRequest = new ProxiedVoiceRequest()
                            {
                                Voice = !string.IsNullOrEmpty(backupVoice) ? backupVoice : PickVoiceBasedOnNameAndGender(character, gender),
                                Text = text,
                                Model = voiceModel.ToString().ToLower(),
                                RawText = rawText,
                                UnfilteredText = originalValue,
                                Character = character,
                                AggressiveCache = aggressiveCache,
                                RedoLine = redoLine,
                                ExtraJsonData = extraJson,
                                Override = overrideGeneration,
                                VersionIdentifier = _versionIdentifier,
                                UseMuteList = useMuteList,
                                VoiceLinePriority = overrideVoiceLinePriority == VoiceLinePriority.None ? voiceLinePriority : overrideVoiceLinePriority,
                            };
                            await SendVoiceRequestWithFallbackAsync(ttsRequest, "TTS", $" voice='{ttsRequest.Voice}'");
                        }
                        if (!recoverLineType && !streamedToResponse)
                        {
                            await memoryStream.CopyToAsync(outputStream, cancellationToken);
                            memoryStream.Position = 0;
                        }
                        if (resp != null && !recoverLineType)
                        {
                            resp.Close();
                        }
                        if (!string.IsNullOrEmpty(_cachePath))
                        {
                            if (succeeded)
                            {
                                if (voiceEngine != "" || characterGendered.ToLower().Contains("narrator"))
                                {
                                    if (!_characterVoices.VoiceCatalogue.ContainsKey(characterGendered))
                                    {
                                        _characterVoices.VoiceCatalogue[characterGendered] = new Dictionary<string, string>();
                                    }
                                    if (!_characterVoices.VoiceEngine.ContainsKey(characterGendered))
                                    {
                                        _characterVoices.VoiceEngine[characterGendered] = new Dictionary<string, string>();
                                    }
                                    if (memoryStream.Length > 0)
                                    {
                                        string relativeFolderPath = characterGendered + "\\";
                                        string filePath = relativeFolderPath + CreateMD5(characterGendered + text) + ".mp3";
                                        _characterVoices.VoiceEngine[characterGendered][text] = voiceEngine;
                                        // New voice lines won't have a catalogue entry yet, so only delete an old cache file
                                        // when this text is replacing an existing generated line.
                                        if (_characterVoices.VoiceCatalogue[characterGendered].TryGetValue(text, out var existingFilePath))
                                        {
                                            string fileToDelete = Path.Combine(_cachePath, existingFilePath);
                                            if (File.Exists(fileToDelete))
                                            {
                                                File.Delete(fileToDelete);
                                            }
                                        }
                                        _characterVoices.VoiceCatalogue[characterGendered][text] = filePath;
                                        Directory.CreateDirectory(Path.Combine(_cachePath, relativeFolderPath));
                                        if (!recoverLineType)
                                        {
                                            using (FileStream stream = new FileStream(Path.Combine(_cachePath, filePath), FileMode.Create, FileAccess.Write, FileShare.Write))
                                            {
                                                await memoryStream.CopyToAsync(stream, cancellationToken);
                                                await memoryStream.FlushAsync(cancellationToken);
                                            }
                                        }
                                        if (_cacheLoaded && !alreadySaving)
                                        {
                                            if (cacheSaveTimer.ElapsedMilliseconds > 30000 || !isServerRequest)
                                            {
                                                if (_characterVoices.VoiceCatalogue.Count > 0)
                                                {
                                                    alreadySaving = true;
                                                    string primaryCache = Path.Combine(_cachePath, "cacheIndex.json");
                                                    if (File.Exists(primaryCache))
                                                    {
                                                        File.Copy(primaryCache, Path.Combine(_cachePath, "cacheIndex_backup.json"), true);
                                                    }
                                                    bool isLocked = true;
                                                    string json = JsonConvert.SerializeObject(_characterVoices, Formatting.Indented);
                                                    while (isLocked)
                                                    {
                                                        try
                                                        {
                                                            await File.WriteAllTextAsync(Path.Combine(_cachePath, "cacheIndex.json"), json, cancellationToken);
                                                            isLocked = false;
                                                        }
                                                        catch
                                                        {
                                                            Thread.Sleep(500);
                                                        }
                                                    }
                                                    alreadySaving = false;
                                                }
                                                cacheSaveTimer.Restart();
                                                //if (cacheTimer.ElapsedMilliseconds > 600000) {
                                                //    RefreshCache(_cacheLocation);
                                                //    cacheTimer.Restart();
                                                //}
                                            }
                                        }
                                    }
                                }
                                memoryStream.Position = 0;
                            }
                        }
                        if (isServerRequest)
                        {
                            memoryStream.DisposeAsync();
                        }
                    }
                }
                catch (OperationCanceledException) when (IsCallerCancellation(cancellationToken))
                {
                    DebugLog("[NPCVoiceManager] GetCharacterAudio cancelled by caller.");
                    return new Tuple<bool, string>(false, "Cancelled");
                }
                catch (OperationCanceledException ex)
                {
                    DebugLog("[NPCVoiceManager] GetCharacterAudio relay request timed out: " + DescribeRelayException(ex));
                    RecordRelayFailure("relay request timed out with " + DescribeRelayException(ex));
                    return new Tuple<bool, string>(false, "RelayUnavailable");
                }
                catch (Exception ex)
                {
                    DebugLog("[NPCVoiceManager] GetCharacterAudio failed: " + ex.ToString());
                    return new Tuple<bool, string>(false, "Error");
                }
            }
            DebugLog($"[GetCharacterAudio] END succeeded={succeeded} voiceEngine='{voiceEngine}' outputStreamLength={outputStream.Length}");
            return new Tuple<bool, string>(succeeded, voiceEngine.Replace("Elevenlabs", "ETTS").Replace("OK", "XTTS"));
        }

        private static async Task CopyRelayAudioWithPlaybackAsync(Stream responseStream, MemoryStream cacheBuffer,
            Action<WaveStream> playbackCallback, CancellationToken cancellationToken)
        {
            var input = new StreamingMp3Input();
            async Task PumpResponseAsync()
            {
                byte[] buffer = new byte[16 * 1024];
                try
                {
                    int read;
                    while ((read = await responseStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                    {
                        await cacheBuffer.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        await input.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                }
                finally
                {
                    input.Complete();
                }
            }

            Task pumpTask = PumpResponseAsync();
            StreamingMp3WaveStream? playerStream = null;
            try
            {
                try
                {
                    playerStream = await Task.Run(() => new StreamingMp3WaveStream(input), cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    DebugLog($"[GetCharacterAudio] Realtime MP3 decoder unavailable; keeping buffered playback: {exception.Message}");
                    input.Complete();
                    await pumpTask;
                    cacheBuffer.Position = 0;
                    return;
                }

                try
                {
                    playbackCallback(playerStream);
                    playerStream = null;
                }
                finally
                {
                    playerStream?.Dispose();
                }
                await pumpTask;
            }
            catch
            {
                input.Complete();
                throw;
            }
        }

        public WaveStream StreamToFoundationReader(Stream stream)
        {
            return new StreamMediaFoundationReader(stream);
        }
        public static string CreateMD5(string input)
        {
            // Use input string to calculate MD5 hash
            using (System.Security.Cryptography.MD5 md5 = System.Security.Cryptography.MD5.Create())
            {
                byte[] inputBytes = System.Text.Encoding.ASCII.GetBytes(input);
                byte[] hashBytes = md5.ComputeHash(inputBytes);

                return Convert.ToHexString(hashBytes); // .NET 5 +

                // Convert the byte array to hexadecimal string prior to .NET 5
                // StringBuilder sb = new System.Text.StringBuilder();
                // for (int i = 0; i < hashBytes.Length; i++)
                // {
                //     sb.Append(hashBytes[i].ToString("X2"));
                // }
                // return sb.ToString();
            }
        }
        private string PickVoiceBasedOnNameAndGender(string character, bool gender)
        {
            if (!string.IsNullOrEmpty(character))
            {
                Random random = new Random(GetSimpleHash(character));
                return !gender ? PickMaleVoice(random.Next(0, 2)) : PickFemaleVoice(random.Next(0, 2));
            }
            else
            {
                return "Bella";
            }
        }
        private static int GetSimpleHash(string s)
        {
            return s.Select(a => (int)a).Sum();
        }
        public string PickMaleVoice(int voice)
        {
            string[] voices = new string[] {
                "Mciv",
                "Zin"
            };
            return voices[voice];
        }
        public string PickFemaleVoice(int voice)
        {
            string[] voices = new string[] {
                "Maiden",
                "Dla"
            };
            return voices[voice];
        }
    }
}
