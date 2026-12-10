using AIDataProxy.XTTS;
using ElevenLabs;
using ElevenLabs.History;
using ElevenLabs.Models;
using ElevenLabs.User;
using ElevenLabs.Voices;
using FFXIVLooseTextureCompiler.Networking;
using NAudio.Lame;
using System.Net.Http.Headers;
using RoleplayingMediaCore.AudioRecycler;
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Speech.Synthesis;
using RoleplayingVoiceCore;
using NAudio.Wave;
using Newtonsoft.Json;

namespace RoleplayingMediaCore
{
    public class RoleplayingMediaManager
    {
        private static bool _debugMode;
        private string _apiKey;
        private ElevenLabsClient? _api;
        private NetworkedClient _networkedClient;
        private CharacterVoices _characterVoices = new CharacterVoices();
        SubscriptionInfo _info = new SubscriptionInfo();
        string _fishAudioCredit;
        public event EventHandler? VoicesUpdated;
        public event EventHandler<ValidationResult>? OnApiValidationComplete;
        public event EventHandler<VoiceFailure>? OnVoiceFailed;
        public event EventHandler<string> XTTSStatus;
        private IReadOnlyList<HistoryItem> _history;
        private bool apiValid;
        private string rpVoiceCache;
        private IReadOnlyList<Voice> _elevenlabsVoices;
        private Voice _elevenLabsVoice;
        private string _xttsVoice;
        private string _voiceTypeElevenlabs;

        private string _installPythonBatch = "call winget install -e -i --id=Python.Python.3.10 --source=winget --scope=machine";

        private string _batchInstall = "call winget install Microsoft.VisualStudio.2022.BuildTools --force --override " +
            "\"--passive --wait --add Microsoft.VisualStudio.Workload.VCTools; include Recommended\"\r\n" +
            "call python -m pip install --upgrade pip\r\n" +
            "call pip3 install --upgrade pip\r\n" +
            "call pip install --upgrade pip setuptools wheel\r\n" +
            "call python -m venv venv\r\n" +
            "call venv\\Scripts\\activate\r\n" +
            "call pip install xtts-api-server\r\n" +
            "call pip install torch==2.1.1+cu118 torchaudio==2.1.1+cu118 --index-url https://download.pytorch.org/whl/cu118\r\n" +
            "call python -m xtts_api_server --deepspeed";

        private string _batchLaunch = "call venv\\Scripts\\activate.bat\r\n" +
            "call python -m xtts_api_server --deepspeed";
        private string[] _xttsVoices;
        private string _voiceTypeXTTS;
        private bool xttsAlreadyEnabled;
        private bool _xttsReady;
        private string _basePath;
        private string installBatchFile;
        private bool _pythonAutoInstalled;
        private string pythonBatchFile;
        private string _microsoftNarratorVoice;
        private string[] _microsoftNarratorVoices;
        private string _microsoftNarratorVoiceType;
        private string _fishAudioVoiceType;
        private string[] _fishAudioVoices;
        private Dictionary<string, string> _fishAudioVoiceMap = new Dictionary<string, string>();
        public Dictionary<string, string> FishAudioVoiceMap => _fishAudioVoiceMap;
        private string _cttsVoiceType;
        public string FishAudioApiKey { get; set; }
        public string ElevenLabsApiKey { get; set; }
        public string CTTSAddress { get; set; }
        private bool _readUnquotedText;

        public event EventHandler<string> InitializationCallbacks;
        public RoleplayingMediaManager(string cache, NetworkedClient client, CharacterVoices? characterVoices = null, EventHandler<string> initializationCallbacks = null)
        {
            rpVoiceCache = cache;
            _networkedClient = client;
            _characterVoices = characterVoices;
            InitializationCallbacks += initializationCallbacks;
        }

        public RoleplayingMediaManager(string apiKey, string cache, NetworkedClient client,
            CharacterVoices? characterVoices = null, EventHandler<string> initializationCallbacks = null)
            : this(cache, client, characterVoices, initializationCallbacks)
        {
            ElevenLabsApiKey = apiKey;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                apiValid = false;
            }
            else
            {
                _apiKey = apiKey;
                Task.Run(() => SetAPI(apiKey));
            }

            Task.Run(() =>
            {
                RefreshElevenlabsSubscriptionInfo();
                RefreshFishAudioSubscriptionInfo();
                GetVoiceListElevenlabs();
                Directory.CreateDirectory(cache);
                string script = @"cd /d" + cache + "\r\n" + _batchInstall;
                installBatchFile = Path.Combine(cache, "install.bat");
                File.WriteAllText(installBatchFile, script);
                script = @"cd /d" + cache + "\r\n" + _installPythonBatch;
                pythonBatchFile = Path.Combine(cache, "pythonInstall.bat");
                File.WriteAllText(pythonBatchFile, script);
            });
        }

        public void InstallPython()
        {
            string? batchPath = pythonBatchFile;
            if (string.IsNullOrWhiteSpace(batchPath) || !File.Exists(batchPath))
            {
                InitializationCallbacks?.Invoke(this, "[Roleplaying Voice Core] Python installer is not ready yet.");
                return;
            }

            var processStart = new ProcessStartInfo(batchPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = false,
                RedirectStandardInput = true,
                CreateNoWindow = true
            };
            var process = new Process { StartInfo = processStart, EnableRaisingEvents = true };
            process.OutputDataReceived += Process_OutputDataReceived;
            process.ErrorDataReceived += Process_ErrorDataReceived;
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            InitializationCallbacks?.Invoke(this, "[Roleplaying Voice Core] Python not detected, attempting to auto install.");
            _pythonAutoInstalled = true;
        }

        public void InitializeElevenlabs()
        {
            if (string.IsNullOrWhiteSpace(ElevenLabsApiKey))
            {
                apiValid = false;
            }
            else
            {
                if (!string.IsNullOrEmpty(ElevenLabsApiKey))
                {
                    apiValid = true;
                }
                // Spin a new thread for this
                Task.Run(() =>
                {
                    SetAPI(ElevenLabsApiKey);
                });
            }
            Task.Run(() =>
            {
                RefreshElevenlabsSubscriptionInfo();
                GetVoiceListElevenlabs();
            });
        }

        public void InitializeXTTS()
        {
            Task.Run(() =>
            {
                if (!xttsAlreadyEnabled)
                {
                    xttsAlreadyEnabled = true;
                    if (!XTTSCommunicator.SetSpeakers(Path.Combine(rpVoiceCache, "speakers")))
                    {
                        if (File.Exists(Path.Combine(rpVoiceCache, "xtts_models\\v2.0.2\\model.pth")))
                        {
                            LaunchXTTS(rpVoiceCache);
                        }
                    }
                    else
                    {
                        InitializationCallbacks?.Invoke(this, "[Roleplaying Voice Core] Player voices are ready!");
                        _xttsReady = true;
                    }
                }
            });
        }

        public void InstallXTTS(string cache)
        {
            InitializationCallbacks?.Invoke(this, "[Roleplaying Voice Core] Attempting to install C++ build tools please accept the UAC prompt that appears, as this dependency is required for XTTS installation to function. If the UAC prompt was rejected, restart Artemis to try again.");
            var processStart = new ProcessStartInfo(installBatchFile);
            processStart.UseShellExecute = false;
            Process process = new Process();
            process.StartInfo = processStart;
            process.Start();
            InitializationCallbacks?.Invoke(this, "[Roleplaying Voice Core] Installing dependencies, this may take a while. You can keep playing while you wait (we'll let you know when its done)");
        }

        private void Process_ErrorDataReceived(object sender, DataReceivedEventArgs e)
        {
            try
            {
                if (e != null)
                {
                    XTTSStatus?.Invoke(this, e.Data);
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        if (e.Data.Contains("Uvicorn running on"))
                        {
                            InitializationCallbacks?.Invoke(this, "[Roleplaying Voice Core] Player voices are ready!");
                            _xttsReady = true;
                        }
                        if (e.Data.Contains("error: Microsoft Visual C++ 14.0 or greater is required."))
                        {
                            InitializationCallbacks?.Invoke(this, "[Roleplaying Voice Core] XTTS installation failed. Missing Microsoft C++ 14.0 or greater. Install that, and re-launch Artemis.");
                            _xttsReady = true;
                        }
                    }
                }
            }
            catch
            {

            }
        }

        private void Process_OutputDataReceived(object sender, DataReceivedEventArgs e)
        {
            try
            {
                if (XTTSStatus != null)
                {
                    XTTSStatus?.Invoke(this, e.Data);
                }
                if (e.Data.Contains("error: Microsoft Visual C++ 14.0 or greater is required."))
                {
                    InitializationCallbacks?.Invoke(this, "[Roleplaying Voice Core] XTTS installation failed. Missing Microsoft C++ 14.0 or greater. Install that, and re-launch Artemis.");
                    _xttsReady = true;
                }
            }
            catch
            {

            }
        }

        public void LaunchXTTS(string cache)
        {
            UpdateBatch(cache);
            string folder = @"cd /d" + cache + "\r\n" + _batchLaunch;
            string batchFile = Path.Combine(cache, "launchXTTS.bat");
            File.WriteAllText(batchFile, folder);
            var processStart = new ProcessStartInfo(batchFile);
            processStart.RedirectStandardOutput = true;
            processStart.RedirectStandardError = true;
            processStart.WindowStyle = ProcessWindowStyle.Hidden;
            processStart.UseShellExecute = false;
            processStart.RedirectStandardInput = true;
            processStart.CreateNoWindow = true;
            Process process = new Process();
            process.StartInfo = processStart;
            process.OutputDataReceived += Process_OutputDataReceived;
            process.ErrorDataReceived += Process_ErrorDataReceived;
            process.EnableRaisingEvents = true;
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            InitializationCallbacks?.Invoke(this, "[Roleplaying Voice Core] Initializing player voices.");
        }

        public void UpdateBatch(string cache)
        {
            string batch = $"@echo off\r\n\r\nrem This file is UTF-8 encoded, so we need to update the current code page while executing it\r\nfor /f \"tokens=2 delims=:.\" %%a in ('\"%SystemRoot%\\System32\\chcp.com\"') do (\r\n    set _OLD_CODEPAGE=%%a\r\n)\r\nif defined _OLD_CODEPAGE (\r\n    \"%SystemRoot%\\System32\\chcp.com\" 65001 > nul\r\n)\r\n\r\nset VIRTUAL_ENV={Path.Combine(cache, "venv\\")}\r\n\r\nif not defined PROMPT set PROMPT=$P$G\r\n\r\nif defined _OLD_VIRTUAL_PROMPT set PROMPT=%_OLD_VIRTUAL_PROMPT%\r\nif defined _OLD_VIRTUAL_PYTHONHOME set PYTHONHOME=%_OLD_VIRTUAL_PYTHONHOME%\r\n\r\nset _OLD_VIRTUAL_PROMPT=%PROMPT%\r\nset PROMPT=(venv) %PROMPT%\r\n\r\nif defined PYTHONHOME set _OLD_VIRTUAL_PYTHONHOME=%PYTHONHOME%\r\nset PYTHONHOME=\r\n\r\nif defined _OLD_VIRTUAL_PATH set PATH=%_OLD_VIRTUAL_PATH%\r\nif not defined _OLD_VIRTUAL_PATH set _OLD_VIRTUAL_PATH=%PATH%\r\n\r\nset PATH=%VIRTUAL_ENV%\\Scripts;%PATH%\r\nset VIRTUAL_ENV_PROMPT=(venv) \r\n\r\n:END\r\nif defined _OLD_CODEPAGE (\r\n    \"%SystemRoot%\\System32\\chcp.com\" %_OLD_CODEPAGE% > nul\r\n    set _OLD_CODEPAGE=\r\n)\r\n";
            File.WriteAllText(Path.Combine(cache, "venv\\Scripts\\activate.bat"), batch);
        }
        public CharacterVoices CharacterVoices { get => _characterVoices; set => _characterVoices = value; }
        public string ApiKey { get => _apiKey; set => _apiKey = value; }
        public SubscriptionInfo Info { get => _info; set => _info = value; }
        public string FishAudioCredit { get => _fishAudioCredit; set => _fishAudioCredit = value; }
        public NetworkedClient NetworkedClient { get => _networkedClient; set => _networkedClient = value; }
        public bool XttsReady { get => _xttsReady; set => _xttsReady = value; }
        public string BasePath
        {
            get => _basePath;
            set
            {
                _basePath = value;
                AudioConversionHelper.NativeLibrarySearchPath = value;
            }
        }
        public bool ReadUnquotedText { get => _readUnquotedText; set => _readUnquotedText = value; }
        public static bool DebugMode { get => _debugMode; set => _debugMode = value; }

        public async Task<bool> ApiValidation(string key)
        {
            if (!string.IsNullOrWhiteSpace(key) && key.All(c => char.IsAsciiLetterOrDigit(c)))
            {
                var api = new ElevenLabsClient(key);
                apiValid = true;
                try
                {
                    await api.UserEndpoint.GetUserInfoAsync();
                }
                catch (Exception e)
                {
                    var errorMain = e.Message.ToString();
                    if (errorMain.Contains("invalid_api_key"))
                    {
                        apiValid = false;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(key))
            {
                apiValid = false;
            }
            ValidationResult validationResult = new ValidationResult();
            validationResult.ValidationSuceeded = apiValid;
            OnApiValidationComplete?.Invoke(this, validationResult);
            if (apiValid)
            {
                return true;
            }
            return false;
        }

        public async Task<string[]> GetVoiceListElevenlabs()
        {
            ValidationResult state = new ValidationResult();
            List<string> voicesNames = new List<string>();
            if (_api != null)
            {
                int failure = 0;
                while (failure < 10)
                {
                    try
                    {
                        _elevenlabsVoices = await _api.VoicesEndpoint.GetAllVoicesAsync();
                        break;
                    }
                    catch (Exception e)
                    {
                        var errorVoiceList = e.Message.ToString();
                        if (errorVoiceList.Contains("invalid_api_key"))
                        {
                            apiValid = false;
                            state.ValidationState = 3;
                            OnApiValidationComplete?.Invoke(this, state);
                        }
                        else
                        {
                            failure++;
                        }
                    }
                }
            }
            voicesNames.Add("None");
            if (_elevenlabsVoices != null)
            {
                foreach (var voice in _elevenlabsVoices)
                {
                    voicesNames.Add(voice.Name);
                }
            }
            return voicesNames.ToArray();
        }
        public async Task<string[]> GetVoiceListXTTS()
        {
            ValidationResult state = new ValidationResult();
            List<string> voicesNames = new List<string>();
            string path = Path.Combine(rpVoiceCache, "speakers");
            Directory.CreateDirectory(path);
            if (Directory.Exists(path))
            {
                _xttsVoices = Directory.GetFiles(path);
                voicesNames.Add("None");
                if (_xttsVoices != null)
                {
                    foreach (var voice in _xttsVoices)
                    {
                        if (voice.EndsWith(".wav"))
                        {
                            voicesNames.Add(Path.GetFileNameWithoutExtension(voice));
                        }
                    }
                }
            }
            return voicesNames.ToArray();
        }
        public void SetAPI(string apiKey)
        {
            _api = new ElevenLabsClient(apiKey);
            apiValid = true;
            ValidationResult validationResult = new ValidationResult();
            validationResult.ValidationSuceeded = apiValid;
            OnApiValidationComplete?.Invoke(this, validationResult);
        }
        public void RefreshFishAudioSubscriptionInfo()
        {
            Task.Run(async delegate
            {
                if (!string.IsNullOrEmpty(FishAudioApiKey))
                {
                    try
                    {
                        using (var client = new HttpClient())
                        {
                            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", FishAudioApiKey);
                            var response = await client.GetAsync("https://api.fish.audio/wallet/self/api-credit");
                            if (response.IsSuccessStatusCode)
                            {
                                var content = await response.Content.ReadAsStringAsync();
                                dynamic json = Newtonsoft.Json.JsonConvert.DeserializeObject(content);
                                FishAudioCredit = json.credit != null ? json.credit.ToString() : null;
                            }
                            else
                            {
                                FishAudioCredit = null;
                            }
                        }
                    }
                    catch
                    {
                        FishAudioCredit = null;
                    }
                }
            });
        }
        public void RefreshElevenlabsSubscriptionInfo()
        {
            Task.Run(async delegate
            {
                ValidationResult state = new ValidationResult();
                SubscriptionInfo? value = null;
                if (_api != null)
                {
                    int failure = 0;
                    while (failure < 10)
                    {
                        try
                        {
                            value = await _api.UserEndpoint.GetSubscriptionInfoAsync();
                            break;
                        }
                        catch (Exception e)
                        {
                            var errorSubInfo = e.Message.ToString();
                            if (errorSubInfo.Contains("invalid_api_key"))
                            {
                                apiValid = false;
                                state.ValidationState = 3;
                                OnApiValidationComplete?.Invoke(this, state);
                            }
                            else
                            {
                                failure++;
                            }
                        }
                    }
                }
                _info = value;
            }
            );
        }

        public async void SetVoiceElevenlabs(string voiceType)
        {
            _voiceTypeElevenlabs = voiceType.ToLower();
            ValidationResult state = new ValidationResult();
            if (_api != null)
            {
                try
                {
                    _elevenlabsVoices = await _api.VoicesEndpoint.GetAllVoicesAsync();
                }
                catch (Exception e)
                {
                    var errorVoiceGen = e.Message.ToString();
                    if (errorVoiceGen.Contains("invalid_api_key"))
                    {
                        apiValid = false;
                        state.ValidationState = 3;
                        OnApiValidationComplete?.Invoke(this, state);
                    }
                }
                if (_elevenlabsVoices != null)
                {
                    foreach (var voice in _elevenlabsVoices)
                    {
                        if (voice.Name.ToLower().Contains(_voiceTypeElevenlabs))
                        {
                            if (voice != null)
                            {
                                _elevenLabsVoice = voice;
                            }
                            break;
                        }
                    }
                }
            }
        }
        public async void SetVoiceXTTS(string voiceType)
        {
            _voiceTypeXTTS = voiceType.ToLower();
            ValidationResult state = new ValidationResult();
            if (_api != null)
            {
                try
                {
                    _xttsVoices = await GetVoiceListXTTS();
                }
                catch (Exception e)
                {
                    var errorVoiceGen = e.Message.ToString();
                    OnApiValidationComplete?.Invoke(this, state);
                }
                if (_xttsVoices != null)
                {
                    foreach (var voice in _xttsVoices)
                    {
                        if (voice.ToLower().Contains(_voiceTypeXTTS))
                        {
                            if (voice != null)
                            {
                                _xttsVoice = voice;
                            }
                            break;
                        }
                    }
                }
            }
        }
        public async void SetVoiceMicrosoftNarrator(string voiceType)
        {
            _microsoftNarratorVoiceType = voiceType.ToLower();
            ValidationResult state = new ValidationResult();
            if (_api != null)
            {
                try
                {
                    _microsoftNarratorVoices = await GetVoiceListMicrosoftNarrator();
                }
                catch (Exception e)
                {
                    var errorVoiceGen = e.Message.ToString();
                    OnApiValidationComplete?.Invoke(this, state);
                }
                if (_microsoftNarratorVoices != null)
                {
                    foreach (var voice in _microsoftNarratorVoices)
                    {
                        if (voice.ToLower().Contains(_microsoftNarratorVoiceType))
                        {
                            if (voice != null)
                            {
                                _microsoftNarratorVoice = voice;
                            }
                            break;
                        }
                    }
                }
            }
        }

        public void SetVoiceFishAudio(string voiceType)
        {
            _fishAudioVoiceType = voiceType;
        }

        public void SetVoiceCTTS(string voiceType)
        {
            _cttsVoiceType = voiceType;
        }

        public Task<string> DoVoiceFishAudioWithSpecificVoice(string sender, string text, bool isEmote, float volume, Vector3 position, bool aggressiveSplicing)
        {
            SetVoiceFishAudio(sender);
            return DoVoiceFishAudio(sender, text, isEmote, volume, position, aggressiveSplicing, false);
        }

        public Task<string> DoVoiceMicrosoftNarratorWithSpecificVoice(string sender, string text, bool isEmote, float volume, Vector3 position, bool aggressiveSplicing)
        {
            SetVoiceMicrosoftNarrator(sender);
            return DoVoiceMicrosoftNarrator(sender, text, isEmote, volume, position, aggressiveSplicing, false);
        }

        public Task<string> DoCTTSWithSpecificVoice(string sender, string text, bool isEmote, float volume, Vector3 position, bool aggressiveSplicing)
        {
            SetVoiceCTTS(sender);
            return DoVoiceCTTS(sender, text, isEmote, volume, position, aggressiveSplicing, false);
        }
        public async Task<string> DoVoiceElevenlabs(string sender, string text,
            bool isEmote, float volume, Vector3 position, bool aggressiveSplicing, bool useSync)
        {
            string clipPath = "";
            string hash = Shai1Hash(sender + text);
            if (_elevenLabsVoice == null)
            {
                if (_elevenlabsVoices == null)
                {
                    await GetVoiceListElevenlabs();
                }
                if (_elevenlabsVoices != null)
                {
                    foreach (var voice in _elevenlabsVoices)
                    {
                        if (voice.Name.ToLower().Contains(_voiceTypeElevenlabs))
                        {
                            if (voice != null)
                            {
                                _elevenLabsVoice = voice;
                            }
                            break;
                        }
                    }
                }
            }

            if (_elevenLabsVoice != null)
            {
                try
                {
                    if (!text.StartsWith("(") && !text.EndsWith(")") && !(isEmote && (!text.Contains(@"""") || text.Contains(@"“"))))
                    {
                        string stitchedPath = Path.Combine(rpVoiceCache + @"\Outgoing", _elevenLabsVoice + "-" + hash + ".mp3");
                        Directory.CreateDirectory(Path.GetDirectoryName(stitchedPath));
                        if (!File.Exists(stitchedPath))
                        {
                            string trimmedText = TrimText(text);
                            Tuple<string, bool>[] audioClips = (trimmedText.Contains(@"""") || trimmedText.Contains(@"“"))
                                ? ExtractQuotationsToList(trimmedText, aggressiveSplicing) : (aggressiveSplicing ? AggressiveWordSplicing(trimmedText) : new Tuple<string, bool>[] { new Tuple<string, bool>(trimmedText, true) });
                            List<string> audioPaths = new List<string>();
                            foreach (var audioClip in audioClips)
                            {
                                if (audioClip.Item2)
                                {
                                    audioPaths.Add(await GetVoicePathElevenlabs(_elevenLabsVoice.Name, audioClip.Item1, _elevenLabsVoice));
                                }
                                else if (_readUnquotedText)
                                {
                                    audioPaths.Add(await GetVoicePathMicrosoftNarrator("Microsoft David Desktop", audioClip.Item1));
                                }
                            }
                            MemoryStream playbackStream = ConcatenateAudio(audioPaths.ToArray());
                            try
                            {
                                using (Stream stitchedStream = File.OpenWrite(stitchedPath))
                                {
                                    playbackStream.Position = 0;
                                    playbackStream.CopyTo(stitchedStream);
                                    stitchedStream.Flush();
                                    stitchedStream.Close();
                                }
                            }
                            catch (Exception e)
                            {
                                OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Failed", Exception = e });
                            }
                        }
                        if (useSync)
                        {
                            Task.Run(() => _networkedClient.SendFile(hash, stitchedPath));
                        }
                        clipPath = stitchedPath;
                        VoicesUpdated?.Invoke(this, EventArgs.Empty);
                    }
                    else
                    {
                        return "";
                    }

                }
                catch (Exception e)
                {
                    OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Elevenlabs TTS failed", Exception = e });
                }
            }
            else
            {
                OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = $"DoVoiceElevenlabs: _elevenLabsVoice was null. Current _voiceTypeElevenlabs: {_voiceTypeElevenlabs}" });
            }
            return clipPath;
        }

        public async Task<string> DoVoiceXTTS(string sender, string text,
    bool isEmote, float volume, Vector3 position, bool aggressiveSplicing, bool useSync, string language = "en")
        {
            string clipPath = "";
            string hash = Shai1Hash(sender + text);
            if (_xttsVoice == null)
            {
                if (_xttsVoices == null)
                {
                    await GetVoiceListXTTS();
                }
                if (_xttsVoices != null)
                {
                    foreach (var voice in _xttsVoices)
                    {
                        if (voice.ToLower().Contains(_voiceTypeXTTS))
                        {
                            if (voice != null)
                            {
                                _xttsVoice = voice;
                            }
                            break;
                        }
                    }
                }
            }

            if (_xttsVoice != null)
            {
                try
                {
                    if (!text.StartsWith("(") && !text.EndsWith(")") && !(isEmote && (!text.Contains(@"""") || text.Contains(@"“"))))
                    {
                        string stitchedPath = Path.Combine(rpVoiceCache + @"\Outgoing", _xttsVoice + "-" + hash + ".mp3");
                        Directory.CreateDirectory(Path.GetDirectoryName(stitchedPath));
                        if (!File.Exists(stitchedPath))
                        {
                            string trimmedText = TrimText(text);
                            Tuple<string, bool>[] audioClips = (trimmedText.Contains(@"""") || trimmedText.Contains(@"“"))
                                ? ExtractQuotationsToList(trimmedText, aggressiveSplicing) : (aggressiveSplicing ? AggressiveWordSplicing(trimmedText) : new Tuple<string, bool>[] { new Tuple<string, bool>(trimmedText, true) });
                            List<string> audioPaths = new List<string>();
                            foreach (var audioClip in audioClips)
                            {
                                if (audioClip.Item2)
                                {
                                    audioPaths.Add(await GetVoicePathXTTS(_xttsVoice, audioClip.Item1, language));
                                }
                                else if (_readUnquotedText)
                                {
                                    audioPaths.Add(await GetVoicePathMicrosoftNarrator("Microsoft David Desktop", audioClip.Item1));
                                }
                            }
                            MemoryStream playbackStream = ConcatenateAudio(audioPaths.ToArray());
                            try
                            {
                                using (Stream stitchedStream = File.OpenWrite(stitchedPath))
                                {
                                    playbackStream.Position = 0;
                                    playbackStream.CopyTo(stitchedStream);
                                    stitchedStream.Flush();
                                    stitchedStream.Close();
                                }
                            }
                            catch (Exception e)
                            {
                                OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Failed", Exception = e });
                            }
                        }
                        if (useSync)
                        {
                            Task.Run(() => _networkedClient.SendFile(hash, stitchedPath));
                        }
                        clipPath = stitchedPath;
                        VoicesUpdated?.Invoke(this, EventArgs.Empty);
                    }
                    else
                    {
                        return "";
                    }

                }
                catch
                {

                }
            }
            return clipPath;
        }
        public async Task<string> DoVoiceMicrosoftNarrator(string sender, string text,
bool isEmote, float volume, Vector3 position, bool aggressiveSplicing, bool useSync)
        {
            string clipPath = "";
            string hash = Shai1Hash(sender + text);
            if (_microsoftNarratorVoice == null)
            {
                if (_microsoftNarratorVoices == null)
                {
                    await GetVoiceListMicrosoftNarrator();
                }
                if (_microsoftNarratorVoices != null)
                {
                    foreach (var voice in _microsoftNarratorVoices)
                    {
                        if (voice.ToLower().Contains(_microsoftNarratorVoiceType))
                        {
                            if (voice != null)
                            {
                                _microsoftNarratorVoice = voice;
                            }
                            break;
                        }
                    }
                }
            }

            if (_microsoftNarratorVoice != null)
            {
                string voice = _microsoftNarratorVoice;
                try
                {
                    if (!text.StartsWith("(") && !text.EndsWith(")") && !(isEmote && (!text.Contains(@"""") || text.Contains(@"“"))))
                    {
                        string stitchedPath = Path.Combine(rpVoiceCache + @"\Outgoing", voice + "-" + hash + ".mp3");
                        Directory.CreateDirectory(Path.GetDirectoryName(stitchedPath));
                        if (!File.Exists(stitchedPath))
                        {
                            string trimmedText = TrimText(text);
                            Tuple<string, bool>[] audioClips = (trimmedText.Contains(@"""") || trimmedText.Contains(@"“"))
                                ? ExtractQuotationsToList(trimmedText, aggressiveSplicing) : (aggressiveSplicing ? AggressiveWordSplicing(trimmedText) : new Tuple<string, bool>[] { new Tuple<string, bool>(trimmedText, true) });
                            List<string> audioPaths = new List<string>();
                            foreach (var audioClip in audioClips)
                            {
                                if (audioClip.Item2)
                                {
                                    audioPaths.Add(await GetVoicePathMicrosoftNarrator(voice, audioClip.Item1));
                                }
                                else if (_readUnquotedText)
                                {
                                    audioPaths.Add(await GetVoicePathMicrosoftNarrator("Microsoft David Desktop", audioClip.Item1));
                                }
                            }
                            MemoryStream playbackStream = ConcatenateAudio(audioPaths.ToArray());
                            try
                            {
                                using (Stream stitchedStream = File.OpenWrite(stitchedPath))
                                {
                                    playbackStream.Position = 0;
                                    playbackStream.CopyTo(stitchedStream);
                                    stitchedStream.Flush();
                                    stitchedStream.Close();
                                }
                            }
                            catch (Exception e)
                            {
                                OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Failed", Exception = e });
                            }
                        }
                        if (useSync)
                        {
                            Task.Run(() => _networkedClient.SendFile(hash, stitchedPath));
                        }
                        clipPath = stitchedPath;
                        VoicesUpdated?.Invoke(this, EventArgs.Empty);
                    }
                    else
                    {
                        return "";
                    }

                }
                catch
                {

                }
            }
            return clipPath;
        }

        public async Task<string[]> GetVoiceListFishAudio()
        {
            ValidationResult state = new ValidationResult();
            List<string> voicesNames = new List<string>();
            voicesNames.Add("None");
            if (string.IsNullOrEmpty(FishAudioApiKey))
            {
                return voicesNames.ToArray();
            }
            try
            {
                using (HttpClient client = new HttpClient())
                {
                    client.Timeout = TimeSpan.FromMinutes(2);
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FishAudioApiKey);
                    _fishAudioVoiceMap.Clear();

                    try
                    {
                        var response = await client.GetAsync("https://api.fish.audio/model?self=true&page_size=100");
                        if (response.IsSuccessStatusCode)
                        {
                            string responseBody = await response.Content.ReadAsStringAsync();
                            dynamic json = JsonConvert.DeserializeObject(responseBody);
                            if (json != null && json.items != null)
                            {
                                foreach (var item in json.items)
                                {
                                    string title = (string)item.title;
                                    string id = (string)item._id;
                                    if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(id))
                                    {
                                        if (!_fishAudioVoiceMap.ContainsKey(title))
                                        {
                                            voicesNames.Add(title);
                                            _fishAudioVoiceMap[title] = id;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch { }

                    for (int page = 1; page <= 5; page++)
                    {
                        try
                        {
                            var response = await client.GetAsync($"https://api.fish.audio/model?page_size=100&page_number={page}&sort_by=task_count");
                            if (response.IsSuccessStatusCode)
                            {
                                string responseBody = await response.Content.ReadAsStringAsync();
                                dynamic json = Newtonsoft.Json.JsonConvert.DeserializeObject(responseBody);
                                if (json != null && json.items != null)
                                {
                                    int countAdded = 0;
                                    foreach (var item in json.items)
                                    {
                                        string title = (string)item.title;
                                        string id = (string)item._id;
                                        if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(id))
                                        {
                                            if (!_fishAudioVoiceMap.ContainsKey(title))
                                            {
                                                voicesNames.Add(title);
                                                _fishAudioVoiceMap[title] = id;
                                                countAdded++;
                                            }
                                        }
                                    }
                                    if (countAdded == 0) break;
                                }
                                else break;
                            }
                            else break;
                        }
                        catch { break; }
                    }
                }
            }
            catch (Exception e)
            {
                var errorVoiceGen = e.Message.ToString();
            }
            OnApiValidationComplete?.Invoke(this, state);
            _fishAudioVoices = voicesNames.ToArray();
            return _fishAudioVoices;
        }

        public async Task<string[]> GetVoiceListMicrosoftNarrator()
        {
            ValidationResult state = new ValidationResult();
            List<string> voicesNames = new List<string>();
            var items = new SpeechSynthesizer().GetInstalledVoices();
            List<string> narratorVoices = new List<string>();
            foreach (var item in items)
            {
                narratorVoices.Add(item.VoiceInfo.Name);
            }
            _microsoftNarratorVoices = narratorVoices.ToArray();
            voicesNames.Add("None");
            if (_microsoftNarratorVoices != null)
            {
                foreach (var voice in _microsoftNarratorVoices)
                {
                    voicesNames.Add(voice);
                }
            }
            return voicesNames.ToArray();
        }
        public async Task<Tuple<string[], string[]>> GetGenderSortedVoiceListsMicrosoftNarrator()
        {
            ValidationResult state = new ValidationResult();
            List<string> voicesNamesMale = new List<string>();
            List<string> voicesNamesFemale = new List<string>();
            var items = new SpeechSynthesizer().GetInstalledVoices();
            foreach (var item in items)
            {
                if (item.VoiceInfo.Gender == VoiceGender.Male)
                {
                    voicesNamesMale.Add(item.VoiceInfo.Name);
                }
                else
                {
                    voicesNamesFemale.Add(item.VoiceInfo.Name);
                }
            }
            return new Tuple<string[], string[]>(voicesNamesMale.ToArray(), voicesNamesFemale.ToArray());
        }

        public async Task<bool> SendSound(string sender, string identifier, string soundOnDisk, float volume, Vector3 position)
        {
            string hash = Shai1Hash(sender + identifier);
            bool sendState = false;
            await Task.Run(async () => { sendState = await _networkedClient.SendFile(hash, soundOnDisk); });
            return sendState;
        }

        public async Task<bool> SendZip(string sender, string soundOnDisk)
        {
            string hash = Shai1Hash(sender);
            bool sendState = false;
            await Task.Run(async () => { sendState = await _networkedClient.SendZip(hash, soundOnDisk); });
            return sendState;
        }

        public async Task<bool> SendShort(string sender, ushort shortvalue)
        {
            string hash = Shai1Hash(sender);
            bool sendState = false;
            await Task.Run(async () => { sendState = await _networkedClient.SendShort(hash, shortvalue); });
            return sendState;
        }
        public async Task<ushort> GetShort(string sender)
        {
            if (_networkedClient != null)
            {
                string hash = Shai1Hash(sender);
                return await _networkedClient.GetShort(hash);
            }
            return 0;
        }

        private async Task<string> GetVoicePathElevenlabs(string voiceType, string trimmedText, Voice characterVoice)
        {
            string audioPath = "";
            var defaultVoiceSettings = new VoiceSettings(0.3f, 1);
            try
            {
                if (!CharacterVoices.VoiceCatalogue.ContainsKey(voiceType))
                {
                    CharacterVoices.VoiceCatalogue[voiceType] = new Dictionary<string, string>();
                }
                if (!CharacterVoices.VoiceCatalogue[(voiceType)].ContainsKey(trimmedText.ToLower()))
                {
                    audioPath = await GetVoiceFromElevenLabs(trimmedText, voiceType, defaultVoiceSettings, characterVoice);
                }
                else if (File.Exists(CharacterVoices.VoiceCatalogue[(voiceType)][trimmedText.ToLower()]))
                {
                    audioPath = CharacterVoices.VoiceCatalogue[(voiceType)][trimmedText.ToLower()];
                }
                else
                {
                    CharacterVoices.VoiceCatalogue[(voiceType)].Remove(trimmedText.ToLower());
                    audioPath = await GetVoiceFromElevenLabs(trimmedText, voiceType, defaultVoiceSettings, characterVoice);
                }
            }
            catch (Exception e)
            {
                OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Failed", Exception = e });
            }
            return audioPath;
        }
        private async Task<string> GetVoicePathXTTS(string voiceType, string trimmedText, string language)
        {
            string audioPath = "";
            try
            {
                if (!CharacterVoices.VoiceCatalogue.ContainsKey(voiceType))
                {
                    CharacterVoices.VoiceCatalogue[voiceType] = new Dictionary<string, string>();
                }
                if (!CharacterVoices.VoiceCatalogue[(voiceType)].ContainsKey(trimmedText.ToLower()))
                {
                    audioPath = await GetVoiceFromXTTS(trimmedText, voiceType, language);
                }
                else if (File.Exists(CharacterVoices.VoiceCatalogue[(voiceType)][trimmedText.ToLower()]))
                {
                    audioPath = CharacterVoices.VoiceCatalogue[(voiceType)][trimmedText.ToLower()];
                }
                else
                {
                    CharacterVoices.VoiceCatalogue[(voiceType)].Remove(trimmedText.ToLower());
                    audioPath = await GetVoiceFromXTTS(trimmedText, voiceType, language);
                }
            }
            catch (Exception e)
            {
                OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Failed", Exception = e });
            }
            return audioPath;
        }

        private async Task<string> GetVoicePathMicrosoftNarrator(string voiceType, string trimmedText)
        {
            string audioPath = "";
            try
            {
                if (!CharacterVoices.VoiceCatalogue.ContainsKey(voiceType))
                {
                    CharacterVoices.VoiceCatalogue[voiceType] = new Dictionary<string, string>();
                }
                if (!CharacterVoices.VoiceCatalogue[(voiceType)].ContainsKey(trimmedText.ToLower()))
                {
                    audioPath = await GetVoiceFromMicrosoftNarrator(trimmedText, voiceType);
                }
                else if (File.Exists(CharacterVoices.VoiceCatalogue[(voiceType)][trimmedText.ToLower()]))
                {
                    audioPath = CharacterVoices.VoiceCatalogue[(voiceType)][trimmedText.ToLower()];
                }
                else
                {
                    CharacterVoices.VoiceCatalogue[(voiceType)].Remove(trimmedText.ToLower());
                    audioPath = await GetVoiceFromMicrosoftNarrator(trimmedText, voiceType);
                }
            }
            catch (Exception e)
            {
                OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Failed", Exception = e });
            }
            return audioPath;
        }

        private async Task<string> GetVoiceFromElevenLabs(string trimmedText, string voiceType,
            VoiceSettings defaultVoiceSettings, Voice characterVoice)
        {
            string audioPath = "";
            try
            {
                string unquotedText = trimmedText.Replace(@"""", null);
                string numberAdjusted = char.IsDigit(unquotedText.Last()) ? unquotedText + "." : unquotedText;
                string finalText = @"""" + numberAdjusted + @"""";
                bool foundInHistory = false;
                if (!foundInHistory)
                {
                    audioPath = await _api.TextToSpeechEndpoint
                        .TextToSpeechAsync(finalText, characterVoice,
                        defaultVoiceSettings, new Model("eleven_flash_v2_5"), rpVoiceCache);
                }
                CharacterVoices.VoiceCatalogue[(voiceType)].Add(trimmedText.ToLower(), audioPath);
            }
            catch
            {

            }
            return audioPath;
        }

        private async Task<string> GetVoiceFromXTTS(string trimmedText, string voiceType, string language)
        {
            string audioPath = "";
            try
            {
                string unquotedText = trimmedText.Replace(@"""", null);
                string numberAdjusted = char.IsDigit(unquotedText.Last()) ? unquotedText + "." : unquotedText;
                string finalText = @"""" + numberAdjusted + @"""";
                bool foundInHistory = false;
                byte[] data = null;
                if (!foundInHistory)
                {
                    while (data == null || data.Length == 0)
                    {
                        string speakerPath = Path.Combine(rpVoiceCache, "speakers");
                        if (DebugMode)
                        {
                            XTTSStatus?.Invoke(this, "Speaker path is " + speakerPath);
                        }
                        data = await XTTSCommunicator.GetVoiceData(voiceType, finalText, speakerPath, language);
                        string directory = Path.Combine(rpVoiceCache, "XTTS\\" + voiceType + "\\");
                        Directory.CreateDirectory(directory);
                        if (DebugMode)
                        {
                            XTTSStatus?.Invoke(this, "Output directory is " + directory);
                        }
                        audioPath = Path.Combine(directory, Guid.NewGuid() + ".mp3");
                        if (DebugMode)
                        {
                            XTTSStatus?.Invoke(this, "Audio file output directory is" + audioPath);
                        }
                        await File.WriteAllBytesAsync(audioPath, data);
                    }
                }
                CharacterVoices.VoiceCatalogue[(voiceType)].Add(trimmedText.ToLower(), audioPath);
            }
            catch
            {

            }
            return audioPath;
        }
        private async Task<string> GetVoiceFromMicrosoftNarrator(string trimmedText, string voiceType)
        {
            string audioPath = "";
            try
            {
                string unquotedText = trimmedText.Replace(@"""", null);
                string numberAdjusted = char.IsDigit(unquotedText.Last()) ? unquotedText + "." : unquotedText;
                string finalText = @"""" + numberAdjusted + @"""";
                bool foundInHistory = false;
                SpeechSynthesizer speechSynthesizer = new SpeechSynthesizer();
                MemoryStream memoryStream = new MemoryStream();
                speechSynthesizer.SetOutputToWaveStream(memoryStream);
                byte[] data = null;
                if (!foundInHistory)
                {
                    while (data == null || data.Length == 0)
                    {
                        speechSynthesizer.SelectVoice(voiceType);
                        speechSynthesizer.Speak(trimmedText);
                        memoryStream.Position = 0;
                        data = await AudioConversionHelper.WaveStreamToMp3Bytes(memoryStream);
                        string directory = Path.Combine(rpVoiceCache, "MSN\\" + voiceType + "\\");
                        Directory.CreateDirectory(directory);
                        audioPath = Path.Combine(directory, Guid.NewGuid() + ".mp3");
                        await File.WriteAllBytesAsync(audioPath, data);
                    }
                }
                CharacterVoices.VoiceCatalogue[(voiceType)].Add(trimmedText.ToLower(), audioPath);
            }
            catch
            {

            }
            return audioPath;
        }

        private string TrimText(string text)
        {
            string newText = text;
            var wordReplacements = new Dictionary<string, string>
            {
                {"XD", "ahahaha" },
                {"lmao", "ahahaha" },
                {"lol", "ahahaha" },
                {"lmfao", "ahahaha" },
                {"kek", "ahahaha" },
                {"kekw", "ahahaha" },
                {"rotflmao", "ahahaha" },
                {"rotflmfao", "ahahaha" },
                {":D", "." },
                {":P", "." },
                {":3", "." },
                {"<3", "love" },
                {"omg", "oh my gosh" }
            };
            foreach (var word in wordReplacements)
            {
                newText = Regex.Replace(newText, $@"(?<=^|\s){word.Key}(?=\s|$)", word.Value, RegexOptions.IgnoreCase);
            }
            foreach (char character in @"@#$%^&*()_+{}\/<>|`~".ToCharArray())
            {
                newText = newText.Replace(character + "", null);
            }
            return newText;
        }

        public MemoryStream ConcatenateAudio(params string[] mp3filenames)
        {
            MemoryStream output = new MemoryStream();
            foreach (string file in mp3filenames)
            {
                if (File.Exists(file))
                {
                    using (Mp3FileReader reader = new Mp3FileReader(file))
                    {
                        if ((output.Position == 0) && (reader.Id3v2Tag != null))
                        {
                            output.Write(reader.Id3v2Tag.RawData,
                                         0,
                                         reader.Id3v2Tag.RawData.Length);
                        }
                        Mp3Frame frame = null;
                        while ((frame = reader.ReadNextFrame()) != null)
                        {
                            output.Write(frame.RawData, 0, frame.RawData.Length);
                        }
                    }
                }
            }
            return output;
        }

        private string ExtractQuotations(string text)
        {
            string newText = "";
            string[] strings = null;
            if (text.Contains(@""""))
            {
                strings = text.Split('"');
            }
            else
            {
                strings = text.Split('“');
            }
            if (strings.Length > 1)
            {
                for (int i = 0; i < strings.Length; i++)
                {
                    if ((i + 1) % 2 == 0)
                    {
                        newText += strings[i] + (strings.Length % 2 == 0 ? " -- " : "");
                    }
                }
                return newText;
            }
            else
            {
                return text;
            }
        }

        private Tuple<string, bool>[] ExtractQuotationsToList(string text, bool aggressiveSplicing)
        {
            string newText = "";
            string[] strings = null;
            List<Tuple<string, bool>> quotes = new List<Tuple<string, bool>>();
            if (text.Contains(@""""))
            {
                strings = text.Split('"');
            }
            else
            {
                strings = text.Split('“');
            }
            if (strings.Length > 1)
            {
                for (int i = 0; i < strings.Length; i++)
                {
                    bool isQuoted = (i + 1) % 2 == 0;
                    if (aggressiveSplicing)
                    {
                        foreach (var item in AggressiveWordSplicing(strings[i].Replace("\"", null).Replace("“", null).Replace(",", " - ")))
                        {
                            quotes.Add(new Tuple<string, bool>(item.Item1, isQuoted));
                        }
                    }
                    else
                    {
                        quotes.Add(new Tuple<string, bool>(strings[i].Replace("\"", null).Replace("“", null).Replace(",", " - "), isQuoted));
                    }
                }
            }
            else
            {
                quotes.Add(new Tuple<string, bool>(text, true));
            }
            return quotes.ToArray();
        }

        private Tuple<string, bool>[] AggressiveWordSplicing(string text)
        {
            string[] strings = null;
            List<Tuple<string, bool>> quotes = new List<Tuple<string, bool>>();
            strings = text.Split(' ');
            string temp = "";
            for (int i = 0; i < strings.Length; i++)
            {
                temp += strings[i] + " ";
                if (strings[i].Contains(",") || (strings[i].Contains(".") && !strings[i].Contains("..."))
                    || strings[i].Contains("!") || strings[i].Contains("?") || strings[i].Contains(";")
                    || strings[i].Contains(":") || strings[i].Contains("·"))
                {
                    quotes.Add(new Tuple<string, bool>(temp.Replace("\"", null).Replace("“", null).Replace(",", "").Trim(), true));
                    temp = "";
                }
            }
            if (!string.IsNullOrEmpty(temp))
            {
                quotes.Add(new Tuple<string, bool>(temp.Replace("\"", null).Replace("“", null).Replace(",", "").Trim(), true));
            }
            return quotes.ToArray();
        }

        public static string CreateMD5(string input)
        {
            // Use input string to calculate MD5 hash
            using (System.Security.Cryptography.MD5 md5 = System.Security.Cryptography.MD5.Create())
            {
                byte[] inputBytes = System.Text.Encoding.ASCII.GetBytes(input);
                byte[] hashBytes = md5.ComputeHash(inputBytes);
                return Convert.ToHexString(hashBytes); // .NET 5 +
            }
        }
        public static string Shai1Hash(string input)
        {
            using var sha1 = SHA1.Create();
            return Convert.ToHexString(sha1.ComputeHash(Encoding.UTF8.GetBytes(input)));
        }

        public async Task<string> GetSound(string sender, string identifier, float volume,
            Vector3 centerPosition, bool isShoutYell, string? subDirectory = null, bool ignoreCache = false)
        {
            string path = "";
            if (_networkedClient != null)
            {
                KeyValuePair<Vector3, string> data = new KeyValuePair<Vector3, string>();
                Guid id = Guid.NewGuid();
                string hash = Shai1Hash(sender + identifier);
                string localPath = Path.Combine(rpVoiceCache + subDirectory, (!ignoreCache ? hash : id) + ".mp3");
                if (!File.Exists(localPath) || ignoreCache)
                {
                    data = await _networkedClient.GetFile(hash, rpVoiceCache + subDirectory, id.ToString());
                    path = data.Value;
                }
                else
                {
                    path = localPath;
                }
            }
            return path;
        }
        public async Task<string> GetZip(string sender, string path)
        {
            if (_networkedClient != null)
            {
                string hash = Shai1Hash(sender);
                return await _networkedClient.GetZip(hash, path);
            }
            return "";
        }

        private async Task<string> GetVoiceFromFishAudio(string trimmedText, string voiceType)
        {
            string audioPath = "";
            string unquotedText = trimmedText.Replace(@"""", null);
            string numberAdjusted = char.IsDigit(unquotedText.Last()) ? unquotedText + "." : unquotedText;
            if (string.IsNullOrEmpty(FishAudioApiKey)) return "";
            // Retrieve the actual ID from the map if it exists
            string referenceId = voiceType;
            try
            {
                if (_fishAudioVoiceMap.ContainsKey(voiceType))
                {
                    referenceId = _fishAudioVoiceMap[voiceType];
                }

                using (HttpClient client = new HttpClient())
                {
                    client.Timeout = TimeSpan.FromMinutes(2);
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FishAudioApiKey);
                    client.DefaultRequestHeaders.Add("model", "s2.1-pro-free");

                    var payload = new
                    {
                        text = numberAdjusted,
                        reference_id = referenceId,
                        format = "mp3"
                    };

                    var content = new StringContent(Newtonsoft.Json.JsonConvert.SerializeObject(payload), System.Text.Encoding.UTF8, "application/json");
                    var response = await client.PostAsync("https://api.fish.audio/v1/tts", content);

                    if (response.IsSuccessStatusCode)
                    {
                        byte[] data = await response.Content.ReadAsByteArrayAsync();
                        string directory = Path.Combine(rpVoiceCache, "FishAudio\\" + voiceType + "\\");
                        Directory.CreateDirectory(directory);
                        audioPath = Path.Combine(directory, Guid.NewGuid() + ".mp3");
                        await File.WriteAllBytesAsync(audioPath, data);
                        CharacterVoices.VoiceCatalogue[(voiceType)].Add(trimmedText.ToLower(), audioPath);
                    }
                    else
                    {
                        string errorResponse = await response.Content.ReadAsStringAsync();
                        OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = $"Fish Audio API Error: {response.StatusCode} - {errorResponse}" });
                    }
                }
            }
            catch (Exception e)
            {
                try
                {
                    using (HttpClient client = new HttpClient())
                    {
                        client.Timeout = TimeSpan.FromMinutes(2);
                        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FishAudioApiKey);
                        client.DefaultRequestHeaders.Add("model", "s2.1-pro");

                        var payload = new
                        {
                            text = numberAdjusted,
                            reference_id = referenceId,
                            format = "mp3"
                        };

                        var content = new StringContent(Newtonsoft.Json.JsonConvert.SerializeObject(payload), System.Text.Encoding.UTF8, "application/json");
                        var response = await client.PostAsync("https://api.fish.audio/v1/tts", content);

                        if (response.IsSuccessStatusCode)
                        {
                            byte[] data = await response.Content.ReadAsByteArrayAsync();
                            string directory = Path.Combine(rpVoiceCache, "FishAudio\\" + voiceType + "\\");
                            Directory.CreateDirectory(directory);
                            audioPath = Path.Combine(directory, Guid.NewGuid() + ".mp3");
                            await File.WriteAllBytesAsync(audioPath, data);
                            CharacterVoices.VoiceCatalogue[(voiceType)].Add(trimmedText.ToLower(), audioPath);
                        }
                        else
                        {
                            string errorResponse = await response.Content.ReadAsStringAsync();
                            OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = $"Fish Audio API Error: {response.StatusCode} - {errorResponse}" });
                        }
                    }
                }
                catch (Exception e2)
                {
                    OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Fish Audio exception", Exception = e2 });
                }
            }
            return audioPath;
        }

        private async Task<string> GetVoiceFromCTTS(string trimmedText, string voiceType, string language)
        {
            string audioPath = "";
            try
            {
                string unquotedText = trimmedText.Replace(@"""", null);
                string numberAdjusted = char.IsDigit(unquotedText.Last()) ? unquotedText + "." : unquotedText;

                string speakerPath = "";
                if (voiceType.Contains(".wav"))
                {
                    speakerPath = voiceType;
                }
                else
                {
                    speakerPath = Path.Combine(rpVoiceCache, "speakers\\" + voiceType + ".wav");
                }
                if (!File.Exists(speakerPath)) return "";

                string cttsAddr = string.IsNullOrEmpty(CTTSAddress) ? "http://localhost:8308" : CTTSAddress;

                byte[] data = await AIDataProxy.CTTS.CTTSCommunicator.GetVoiceData(numberAdjusted, speakerPath, language, cttsAddr);
                if (data != null && data.Length > 0)
                {
                    string directory = Path.Combine(rpVoiceCache, "CTTS\\" + voiceType + "\\");
                    Directory.CreateDirectory(directory);
                    audioPath = Path.Combine(directory, Guid.NewGuid() + ".mp3");
                    await File.WriteAllBytesAsync(audioPath, data);
                    CharacterVoices.VoiceCatalogue[(voiceType)].Add(trimmedText.ToLower(), audioPath);
                }
            }
            catch { }
            return audioPath;
        }

        public async Task<string> DoVoiceFishAudio(string sender, string text,
bool isEmote, float volume, Vector3 position, bool aggressiveSplicing, bool useSync)
        {
            string clipPath = "";
            string hash = Shai1Hash(sender + text);
            if (_fishAudioVoiceType != null)
            {
                string voice = _fishAudioVoiceType;
                try
                {
                    if (!text.StartsWith("(") && !text.EndsWith(")") && !(isEmote && (!text.Contains(@"""") || text.Contains(@"?o"))))
                    {
                        string stitchedPath = Path.Combine(rpVoiceCache + @"\Outgoing", voice + "-" + hash + ".mp3");
                        Directory.CreateDirectory(Path.GetDirectoryName(stitchedPath));
                        if (!File.Exists(stitchedPath))
                        {
                            string trimmedText = TrimText(text);
                            Tuple<string, bool>[] audioClips = (trimmedText.Contains(@"""") || trimmedText.Contains(@"?o"))
                                ? ExtractQuotationsToList(trimmedText, aggressiveSplicing) : (aggressiveSplicing ? AggressiveWordSplicing(trimmedText) : new Tuple<string, bool>[] { new Tuple<string, bool>(trimmedText, true) });
                            List<string> audioPaths = new List<string>();
                            foreach (var audioClip in audioClips)
                            {
                                if (audioClip.Item2)
                                {
                                    audioPaths.Add(await GetVoicePathFishAudio(voice, audioClip.Item1));
                                }
                                else if (_readUnquotedText)
                                {
                                    audioPaths.Add(await GetVoicePathFishAudio(voice, audioClip.Item1));
                                }
                            }
                            MemoryStream playbackStream = ConcatenateAudio(audioPaths.ToArray());
                            try
                            {
                                using (Stream stitchedStream = File.OpenWrite(stitchedPath))
                                {
                                    playbackStream.Position = 0;
                                    playbackStream.CopyTo(stitchedStream);
                                    stitchedStream.Flush();
                                    stitchedStream.Close();
                                }
                            }
                            catch (Exception e)
                            {
                                OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Failed", Exception = e });
                            }
                        }
                        if (useSync)
                        {
                            Task.Run(() => _networkedClient.SendFile(hash, stitchedPath));
                        }
                        clipPath = stitchedPath;
                        VoicesUpdated?.Invoke(this, EventArgs.Empty);
                    }
                }
                catch { }
            }
            return clipPath;
        }

        public async Task<string> DoVoiceCTTS(string sender, string text,
bool isEmote, float volume, Vector3 position, bool aggressiveSplicing, bool useSync, string language = "en")
        {
            string clipPath = "";
            string hash = Shai1Hash(sender + text);
            if (_cttsVoiceType != null)
            {
                string voice = _cttsVoiceType;
                try
                {
                    if (!text.StartsWith("(") && !text.EndsWith(")") && !(isEmote && (!text.Contains(@"""") || text.Contains(@"?o"))))
                    {
                        string stitchedPath = Path.Combine(rpVoiceCache + @"\Outgoing", voice + "-" + hash + ".mp3");
                        Directory.CreateDirectory(Path.GetDirectoryName(stitchedPath));
                        if (!File.Exists(stitchedPath))
                        {
                            string trimmedText = TrimText(text);
                            Tuple<string, bool>[] audioClips = (trimmedText.Contains(@"""") || trimmedText.Contains(@"?o"))
                                ? ExtractQuotationsToList(trimmedText, aggressiveSplicing) : (aggressiveSplicing ? AggressiveWordSplicing(trimmedText) : new Tuple<string, bool>[] { new Tuple<string, bool>(trimmedText, true) });
                            List<string> audioPaths = new List<string>();
                            foreach (var audioClip in audioClips)
                            {
                                if (audioClip.Item2)
                                {
                                    audioPaths.Add(await GetVoicePathCTTS(voice, audioClip.Item1, language));
                                }
                                else if (_readUnquotedText)
                                {
                                    audioPaths.Add(await GetVoicePathCTTS(voice, audioClip.Item1, language));
                                }
                            }
                            MemoryStream playbackStream = ConcatenateAudio(audioPaths.ToArray());
                            try
                            {
                                using (Stream stitchedStream = File.OpenWrite(stitchedPath))
                                {
                                    playbackStream.Position = 0;
                                    playbackStream.CopyTo(stitchedStream);
                                    stitchedStream.Flush();
                                    stitchedStream.Close();
                                }
                            }
                            catch (Exception e)
                            {
                                OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Failed", Exception = e });
                            }
                        }
                        if (useSync)
                        {
                            Task.Run(() => _networkedClient.SendFile(hash, stitchedPath));
                        }
                        clipPath = stitchedPath;
                        VoicesUpdated?.Invoke(this, EventArgs.Empty);
                    }
                }
                catch { }
            }
            return clipPath;
        }

        private async Task<string> GetVoicePathFishAudio(string voiceType, string trimmedText)
        {
            string audioPath = "";
            try
            {
                if (!CharacterVoices.VoiceCatalogue.ContainsKey(voiceType))
                {
                    CharacterVoices.VoiceCatalogue[voiceType] = new Dictionary<string, string>();
                }
                if (!CharacterVoices.VoiceCatalogue[(voiceType)].ContainsKey(trimmedText.ToLower()))
                {
                    audioPath = await GetVoiceFromFishAudio(trimmedText, voiceType);
                }
                else if (File.Exists(CharacterVoices.VoiceCatalogue[(voiceType)][trimmedText.ToLower()]))
                {
                    audioPath = CharacterVoices.VoiceCatalogue[(voiceType)][trimmedText.ToLower()];
                }
                else
                {
                    CharacterVoices.VoiceCatalogue[(voiceType)].Remove(trimmedText.ToLower());
                    audioPath = await GetVoiceFromFishAudio(trimmedText, voiceType);
                }
            }
            catch (Exception e)
            {
                OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Failed", Exception = e });
            }
            return audioPath;
        }

        private async Task<string> GetVoicePathCTTS(string voiceType, string trimmedText, string language)
        {
            string audioPath = "";
            try
            {
                if (!CharacterVoices.VoiceCatalogue.ContainsKey(voiceType))
                {
                    CharacterVoices.VoiceCatalogue[voiceType] = new Dictionary<string, string>();
                }
                if (!CharacterVoices.VoiceCatalogue[(voiceType)].ContainsKey(trimmedText.ToLower()))
                {
                    audioPath = await GetVoiceFromCTTS(trimmedText, voiceType, language);
                }
                else if (File.Exists(CharacterVoices.VoiceCatalogue[(voiceType)][trimmedText.ToLower()]))
                {
                    audioPath = CharacterVoices.VoiceCatalogue[(voiceType)][trimmedText.ToLower()];
                }
                else
                {
                    CharacterVoices.VoiceCatalogue[(voiceType)].Remove(trimmedText.ToLower());
                    audioPath = await GetVoiceFromCTTS(trimmedText, voiceType, language);
                }
            }
            catch (Exception e)
            {
                OnVoiceFailed?.Invoke(this, new VoiceFailure() { FailureMessage = "Failed", Exception = e });
            }
            return audioPath;
        }
    }
}

public class ValidationResult : EventArgs
{
    public bool ValidationSuceeded { get; set; }
    // ValidationState 3 is meant for api calls failed when they shouldn't have
    // Meaning somehow an invalid key slipped by the validation, or it got invalidated by outside sources
    // Right now the plugin isn't set up to actually make use of it, and this needs to be thought through
    public int ValidationState { get; set; }
}
public class VoiceFailure : EventArgs
{
    string _failureMessage;
    Exception _exception;

    public string FailureMessage { get => _failureMessage; set => _failureMessage = value; }
    public Exception Exception { get => _exception; set => _exception = value; }
}
