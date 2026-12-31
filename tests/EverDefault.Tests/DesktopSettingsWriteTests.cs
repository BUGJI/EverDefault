using System;
using System.Collections.Generic;
using System.IO;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopSettingsWriteTests
    {
        [Theory]
        [InlineData("{}")]
        [InlineData("{\"note\":\"not settings\"}")]
        public void EmptyObjectsCannotAccidentallyResetEverySetting(string json)
        {
            Assert.Throws<InvalidDataException>(() => SettingsWrite.Parse(json, out _));
        }

        [Fact]
        public void LegacyRequestsParseWithoutAPreconditionSoTheDispatcherCanRejectThem()
        {
            var old = new AppSettings { MonitoringEnabled = false, Theme = ThemeMode.Dark };
            var parsed = SettingsWrite.Parse(PipeJson.Serialize(old), out var expected);
            Assert.Null(expected);
            Assert.False(parsed.MonitoringEnabled);
            Assert.Equal(ThemeMode.Dark, parsed.Theme);
        }

        [Fact]
        public void BothVersionsCanReadTheNewRequestAndMetadataDoesNotReachSettings()
        {
            var previous = new AppSettings
            {
                LogRetentionDays = 57,
                PauseUntilUtc = new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(123),
                ServiceAuthorizedSids = new List<string> { "existing" }
            };
            var next = SettingsWrite.ReadCurrent(PipeJson.Serialize(previous));
            next.LogRetentionDays = 63;
            var json = PipeJson.Serialize(SettingsWrite.Create(next, previous));
            Assert.Equal(63, PipeJson.Deserialize<AppSettings>(json).LogRetentionDays);
            var parsed = SettingsWrite.Parse(json, out var expected);
            Assert.Equal(57, expected.LogRetentionDays);
            Assert.Equal(63, parsed.LogRetentionDays);
            Assert.True(SettingsWrite.Matches(expected, previous));
            Assert.False(SettingsWrite.Matches(expected, parsed));
            Assert.DoesNotContain("ExpectedSettings", PipeJson.Serialize(parsed));
            previous.ServiceAuthorizedSids.Clear();
            Assert.False(SettingsWrite.Matches(expected, previous));
            Assert.Equal("existing", Assert.Single(expected.ServiceAuthorizedSids));
        }

        [Fact]
        public void SnapshotTracksRuntimeChangesAndDoesNotAliasInputs()
        {
            var previous = new AppSettings();
            var request = SettingsWrite.Create(previous, previous);
            previous.MonitoringEnabled = false;
            var parsed = SettingsWrite.Parse(PipeJson.Serialize(request), out var expected);
            Assert.True(parsed.MonitoringEnabled);
            Assert.True(expected.MonitoringEnabled);
            Assert.False(SettingsWrite.Matches(expected, previous));
            previous.MonitoringEnabled = true;
            previous.PauseUntilUtc = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Assert.False(SettingsWrite.Matches(expected, previous));
            Assert.False(SettingsWrite.Matches(null, previous));
            Assert.False(SettingsWrite.Matches(expected, null));
        }

        [Theory]
        [InlineData("null")]
        [InlineData("false")]
        [InlineData("\"text\"")]
        [InlineData("[]")]
        [InlineData("{}")]
        [InlineData("{\"MonitoringEnabled\":true}")]
        public void MalformedConditionNeverBecomesALegacySave(string condition)
        {
            var request = SettingsWrite.Create(new AppSettings(), new AppSettings());
            request["ExpectedSettings"] = JToken.Parse(condition);
            Assert.Throws<InvalidDataException>(() => SettingsWrite.Parse(request.ToString(), out _));
        }

        [Fact]
        public void DuplicateConditionsAndCoercedValuesAreRejected()
        {
            var request = SettingsWrite.Create(new AppSettings(), new AppSettings());
            request.Add("expectedSettings", new JObject());
            Assert.Throws<InvalidDataException>(() => SettingsWrite.Parse(request.ToString(), out _));
            Assert.Throws<JsonReaderException>(() => SettingsWrite.Parse(
                "{\"ExpectedSettings\":{},\"ExpectedSettings\":{}}", out _));
            request.Remove("expectedSettings");
            request["ExpectedSettings"]["MonitoringEnabled"] = "true";
            Assert.Throws<InvalidDataException>(() => SettingsWrite.Parse(request.ToString(), out _));
        }

        [Fact]
        public void ConditionalWriteNeedsCompleteNewValuesAndARealRead()
        {
            var request = SettingsWrite.Create(new AppSettings(), new AppSettings());
            request.Remove("MonitoringEnabled");
            Assert.Throws<InvalidDataException>(() => SettingsWrite.Parse(request.ToString(), out _));
            Assert.Throws<ArgumentNullException>(() => SettingsWrite.Create(new AppSettings(), null));
            Assert.Throws<InvalidDataException>(() => SettingsWrite.ReadCurrent("{}"));
        }
    }
}
