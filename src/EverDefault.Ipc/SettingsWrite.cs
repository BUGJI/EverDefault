using System;
using System.IO;
using System.Linq;
using EverDefault.Core.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EverDefault.Ipc
{
    /// <summary>
    /// Conditional save on the existing SaveSettings command. An older service still
    /// sees the AppSettings properties at the root and ignores the extra property.
    /// </summary>
    public static class SettingsWrite
    {
        private const string Expected = "ExpectedSettings";
        public const string ConflictMessage = "设置已被其他操作修改，本次未写入。请核对后重试。";

        public static JObject Create(AppSettings settings, AppSettings expected)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (expected == null) throw new ArgumentNullException(nameof(expected));
            var root = Snapshot(settings);
            root.Add(Expected, Snapshot(expected));
            return root;
        }

        public static AppSettings Parse(string payload, out AppSettings expected)
        {
            var root = ReadObject(payload);
            var conditions = root.Properties().Where(p =>
                string.Equals(p.Name, Expected, StringComparison.OrdinalIgnoreCase)).ToList();
            expected = null;
            // Only absence means a legacy request. An invalid condition must never
            // silently turn a conditional save into an unconditional one.
            if (conditions.Count == 0)
            {
                if (!root.Properties().Any(p => typeof(AppSettings).GetProperty(p.Name,
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                        System.Reflection.BindingFlags.IgnoreCase) != null))
                    throw new InvalidDataException("未收到可识别的设置，未写入更改。");
                return PipeJson.Deserialize<AppSettings>(payload);
            }
            if (conditions.Count != 1) throw new InvalidDataException("重复的设置对照字段。");
            expected = RequireSnapshot(conditions[0].Value as JObject);
            conditions[0].Remove();
            return RequireSnapshot(root);
        }

        public static AppSettings ReadCurrent(string payload) => RequireSnapshot(ReadObject(payload));

        public static bool Matches(AppSettings expected, AppSettings current)
        {
            return expected != null && current != null &&
                   JToken.DeepEquals(Snapshot(expected), Snapshot(current));
        }

        private static JObject ReadObject(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload)) throw new InvalidDataException("设置内容为空。");
            return JObject.Parse(payload, new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
            });
        }

        private static JObject Snapshot(AppSettings settings)
        {
            // Use the same wire format as GetSettings, including its null handling.
            var root = JObject.Parse(PipeJson.Serialize(settings));
            if (root[nameof(AppSettings.ServiceAuthorizedSids)] == null)
                root.Add(nameof(AppSettings.ServiceAuthorizedSids), new JArray());
            return root;
        }

        private static AppSettings RequireSnapshot(JObject source)
        {
            if (source == null) throw new InvalidDataException("设置对照内容必须是对象。");
            var settings = PipeJson.Deserialize<AppSettings>(source.ToString(Formatting.None));
            // Deserializing just {} would otherwise fill in the defaults and appear
            // to match a genuine initial settings document. Reject coerced types too.
            var canonical = Snapshot(settings);
            if (source[nameof(AppSettings.ServiceAuthorizedSids)] == null)
                canonical.Remove(nameof(AppSettings.ServiceAuthorizedSids));
            if (!JToken.DeepEquals(source, canonical))
                throw new InvalidDataException("设置内容不完整或格式不正确。");
            return settings;
        }
    }
}
