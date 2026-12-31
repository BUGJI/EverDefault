using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EverDefault.App
{
    internal sealed class UpdateInfo
    {
        public UpdateInfo(string tag, bool available)
        {
            LatestTag = tag;
            Available = available;
        }

        public bool Available { get; }
        public string LatestTag { get; }

        // Never use untrusted release metadata as a shell launch target.
        public string ReleaseUrl => "https://github.com/BUGJI/EverDefault/releases/latest";
    }

    /// <summary>One in-flight check for both the Settings page and the automatic scheduler.</summary>
    internal sealed class UpdateChecker
    {
        private const string LatestApi =
            "https://api.github.com/repos/BUGJI/EverDefault/releases/latest";
        internal const int MaxResponseBytes = 512 * 1024;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Lazy<HttpClient> Client = new Lazy<HttpClient>(CreateClient);
        internal static readonly UpdateChecker Shared = new UpdateChecker(
            () => Client.Value.GetByteArrayAsync(LatestApi),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "EverDefault", "update-state.json"), () => DateTime.UtcNow);

        private readonly Func<Task<byte[]>> _download;
        private readonly string _statePath;
        private readonly Func<DateTime> _clock;
        private readonly object _gate = new object();
        private Task<UpdateInfo> _request;
        private bool _manualRequested;
        private DateTime? _lastSuccess;

        internal UpdateChecker(Func<Task<byte[]>> download, string statePath, Func<DateTime> clock)
        {
            _download = download;
            _statePath = statePath;
            _clock = clock;
        }

        private static HttpClient CreateClient()
        {
            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(15),
                MaxResponseContentBufferSize = MaxResponseBytes
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("EverDefault");
            return client;
        }

        public static TimeSpan Interval(UpdateInterval interval)
        {
            switch (interval)
            {
                case UpdateInterval.Daily: return TimeSpan.FromDays(1);
                case UpdateInterval.Monthly: return TimeSpan.FromDays(30);
                default: return TimeSpan.FromDays(7);
            }
        }

        internal bool IsDue(UpdateInterval interval)
        {
            lock (_gate)
            {
                var last = _lastSuccess ?? LoadState();
                var now = _clock();
                return last == default(DateTime) || last > now || now - last >= Interval(interval);
            }
        }

        public static Task<UpdateInfo> CheckAsync() => Shared.Request(true);

        // If a manual check joins a background check it owns the dialog. A later manual
        // check also supersedes a notification waiting for the window to leave the tray.
        internal bool ManualRequested
        {
            get { lock (_gate) return _manualRequested; }
        }

        internal Task<UpdateInfo> Request(bool manual)
        {
            lock (_gate)
            {
                if (_request == null || _request.IsCompleted)
                {
                    _manualRequested = manual;
                    _request = FetchAsync();
                }
                else if (manual)
                {
                    _manualRequested = true;
                }
                return _request;
            }
        }

        private async Task<UpdateInfo> FetchAsync()
        {
            var bytes = await _download().ConfigureAwait(false);
            var info = Parse(bytes, CurrentVersion());
            var now = _clock();
            lock (_gate) _lastSuccess = now;
            SaveState(now);
            return info;
        }

        internal static UpdateInfo Parse(byte[] bytes, Version current)
        {
            if (bytes == null || bytes.Length > MaxResponseBytes)
                throw new InvalidDataException("无效或过大的版本信息。");

            var release = JObject.Parse(Utf8.GetString(bytes), new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
            });
            var token = release["tag_name"];
            var tag = token?.Type == JTokenType.String ? (string)token : null;
            Version latest;
            if (!TryParseTag(tag, out latest)
                || (release["draft"] != null && !JToken.DeepEquals(release["draft"], new JValue(false)))
                || (release["prerelease"] != null && !JToken.DeepEquals(release["prerelease"], new JValue(false))))
                throw new InvalidDataException("未获取到有效的正式发布版本。");

            return new UpdateInfo(tag, Normalize(latest) > Normalize(current));
        }

        // release.yml publishes v<Version>. Keep accepting plain versions and an upper-case V,
        // but never allow signs, whitespace, repeated prefixes or arbitrary tag text into a dialog.
        private static bool TryParseTag(string tag, out Version latest)
        {
            latest = null;
            if (string.IsNullOrEmpty(tag) || tag.Length > 44) return false;
            var start = tag[0] == 'v' || tag[0] == 'V' ? 1 : 0;
            for (var i = start; i < tag.Length; i++)
                if (tag[i] != '.' && (tag[i] < '0' || tag[i] > '9')) return false;
            return Version.TryParse(tag.Substring(start), out latest);
        }

        private static Version Normalize(Version version) => new Version(version.Major, version.Minor,
            Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

        public static Version CurrentVersion()
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            return version ?? new Version(0, 0);
        }

        private DateTime LoadState()
        {
            try
            {
                using (var input = File.OpenRead(_statePath))
                using (var reader = new StreamReader(input, Utf8))
                {
                    if (input.Length > 4096) return default(DateTime);
                    var state = JsonConvert.DeserializeObject<UpdateState>(reader.ReadToEnd(),
                        new JsonSerializerSettings { DateTimeZoneHandling = DateTimeZoneHandling.Utc });
                    return state?.LastCheckUtc ?? default(DateTime);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException
                || ex is JsonException || ex is DecoderFallbackException)
            {
                return default(DateTime);
            }
        }

        private void SaveState(DateTime now)
        {
            var temp = _statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var directory = Path.GetDirectoryName(_statePath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                File.WriteAllText(temp, JsonConvert.SerializeObject(new UpdateState { LastCheckUtc = now }), Utf8);
                if (File.Exists(_statePath)) File.Replace(temp, _statePath, null);
                else File.Move(temp, _statePath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Keep a successful result and its in-memory timestamp even on a read-only profile.
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private sealed class UpdateState
        {
            public DateTime LastCheckUtc { get; set; }
        }
    }
}
