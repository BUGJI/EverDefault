using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using EverDefault.App;
using EverDefault.App.Services;
using EverDefault.Core.Model;
using Newtonsoft.Json;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class UpdateCheckTests
    {
        private static readonly DateTime Start = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        private static readonly byte[] Release = Body("v999.1.2");

        private static byte[] Body(string tag)
        {
            return Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
            {
                tag_name = tag,
                html_url = "file:///arbitrary.exe",
                draft = false,
                prerelease = false
            }));
        }

        [Theory]
        [InlineData("v2.1.0", false)]
        [InlineData("2.1", false)]
        [InlineData("V2.1.0.0", false)]
        [InlineData("v2.0.99", false)]
        [InlineData("v2.1.0.1", true)]
        [InlineData("2.10", true)]
        public void UsesOnlyOfficialUrlAndComparesNumericVersions(string tag, bool newer)
        {
            var info = UpdateChecker.Parse(Body(tag), new Version(2, 1, 0));
            Assert.Equal(newer, info.Available);
            Assert.Equal(tag, info.LatestTag);
            Assert.Equal("https://github.com/BUGJI/EverDefault/releases/latest", info.ReleaseUrl);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("vv2.3.4")]
        [InlineData("v2.3.4-beta")]
        [InlineData("2.0\n")]
        [InlineData("v+2.0")]
        [InlineData("v2")]
        [InlineData("v2.0.0.0.0")]
        [InlineData("v2147483648.0")]
        public void RejectsMalformedVersions(string tag)
        {
            Assert.Throws<InvalidDataException>(() => UpdateChecker.Parse(Body(tag), new Version(1, 0)));
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"tag_name\":2.3}")]
        [InlineData("{\"tag_name\":\"v2.3\",\"draft\":true}")]
        [InlineData("{\"tag_name\":\"v2.3\",\"prerelease\":true}")]
        public async Task InvalidResponsesNeverAdvanceLastSuccess(string json)
        {
            using (var dir = new TempDirectory())
            {
                var path = dir.File("state.json");
                var bytes = Release;
                var now = Start;
                var checker = new UpdateChecker(() => Task.FromResult(bytes), path, () => now);
                await checker.Request(true);
                var original = File.ReadAllText(path);
                bytes = Encoding.UTF8.GetBytes(json);
                now = now.AddDays(1);
                await Assert.ThrowsAsync<InvalidDataException>(() => checker.Request(true));
                Assert.Equal(original, File.ReadAllText(path));
                Assert.True(checker.IsDue(UpdateInterval.Daily));
            }
        }

        [Fact]
        public void RejectsOversizedMalformedAndAmbiguousResponses()
        {
            var version = new Version(2, 1);
            Assert.Throws<InvalidDataException>(() => UpdateChecker.Parse(
                new byte[UpdateChecker.MaxResponseBytes + 1], version));
            Assert.Throws<DecoderFallbackException>(() => UpdateChecker.Parse(new byte[] { 0xff }, version));
            Assert.Throws<JsonReaderException>(() => UpdateChecker.Parse(
                Encoding.UTF8.GetBytes("{\"tag_name\":\"v2.2\",\"tag_name\":\"v2.3\"}"), version));
        }

        [Fact]
        public async Task StateSurvivesRestartAndClockRollback()
        {
            using (var dir = new TempDirectory())
            {
                var path = dir.File("state.json");
                var now = Start;
                Func<UpdateChecker> create = () =>
                    new UpdateChecker(() => Task.FromResult(Release), path, () => now);
                File.WriteAllText(path, "{broken");
                Assert.True(create().IsDue(UpdateInterval.Monthly));
                File.WriteAllText(path, new string(' ', 4097));
                Assert.True(create().IsDue(UpdateInterval.Monthly));
                await create().Request(false);
                await create().Request(false);
                Assert.Single(Directory.GetFiles(dir.Path));
                now = Start.AddDays(7);
                Assert.True(create().IsDue(UpdateInterval.Weekly));
                Assert.False(create().IsDue(UpdateInterval.Monthly));
                now = Start.AddHours(-1);
                Assert.True(create().IsDue(UpdateInterval.Monthly));
            }
        }

        [Fact]
        public async Task UnwritableStateStillRemembersSuccessfulChecks()
        {
            using (var dir = new TempDirectory())
            {
                var path = dir.File("state.json");
                File.WriteAllText(path, "existing");
                using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var checker = new UpdateChecker(() => Task.FromResult(Release), path, () => Start);
                    Assert.True((await checker.Request(true)).Available);
                    Assert.False(checker.IsDue(UpdateInterval.Daily));
                }
                Assert.Equal("existing", File.ReadAllText(path));
                Assert.Single(Directory.GetFiles(dir.Path));
            }
        }

        [Fact]
        public async Task AutomaticFailureCoolsDownButManualRetryIsImmediate()
        {
            using (var dir = new TempDirectory())
            {
                var calls = 0;
                var now = Start;
                var checker = new UpdateChecker(() =>
                {
                    calls++;
                    return Task.FromException<byte[]>(new IOException("offline"));
                }, dir.File("state.json"), () => now);
                var service = new UpdateService(() => true, new Dialogs(), checker, () => now);
                service.Configure(true, UpdateInterval.Daily);
                now = now.AddMinutes(59);
                service.Configure(true, UpdateInterval.Daily);
                await service.TickAsync();
                Assert.Equal(1, calls);
                await Assert.ThrowsAsync<IOException>(() => checker.Request(true));
                Assert.Equal(2, calls);
                now = now.AddMinutes(1);
                await service.TickAsync();
                Assert.Equal(3, calls);
                now = Start.AddHours(-1);
                await service.TickAsync();
                Assert.Equal(4, calls);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ConcurrentChecksShareOneRequestAndManualOwnsPrompt(bool manualFirst)
        {
            using (var dir = new TempDirectory())
            {
                var now = Start;
                var response = new TaskCompletionSource<byte[]>();
                var calls = 0;
                var checker = new UpdateChecker(() =>
                    ++calls == 1 ? Task.FromResult(Release) : response.Task, dir.File("state.json"), () => now);
                await checker.Request(true);
                var dialogs = new Dialogs();
                var service = new UpdateService(() => true, dialogs, checker, () => now);
                service.Configure(true, UpdateInterval.Daily);
                now = now.AddDays(1);
                var manual = manualFirst ? checker.Request(true) : null;
                var automatic = service.TickAsync();
                if (!manualFirst) manual = checker.Request(true);
                response.SetResult(Release);
                await automatic;
                Assert.True((await manual).Available);
                Assert.Equal(2, calls);
                Assert.Equal(0, dialogs.Prompts);
            }
        }

        [Fact]
        public async Task DisablingWhileInFlightDropsPromptEvenAfterReEnabling()
        {
            using (var dir = new TempDirectory())
            {
                var now = Start;
                var response = new TaskCompletionSource<byte[]>();
                var checker = new UpdateChecker(() => now == Start ? Task.FromResult(Release) : response.Task,
                    dir.File("state.json"), () => now);
                await checker.Request(true);
                var dialogs = new Dialogs();
                var service = new UpdateService(() => true, dialogs, checker, () => now);
                service.Configure(true, UpdateInterval.Daily);
                now = now.AddDays(1);
                var pending = service.TickAsync();
                Assert.False(pending.IsCompleted);
                service.Configure(false, UpdateInterval.Daily);
                service.Configure(true, UpdateInterval.Daily);
                response.SetResult(Release);
                await pending;
                await service.TickAsync();
                Assert.Equal(0, dialogs.Prompts);
            }
        }

        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 0)]
        public async Task HiddenResultsAppearOnceUnlessSupersededByManualCheck(bool manual, int expected)
        {
            using (var dir = new TempDirectory())
            {
                var visible = false;
                var dialogs = new Dialogs();
                var checker = new UpdateChecker(() => Task.FromResult(Release), dir.File("state.json"), () => Start);
                var service = new UpdateService(() => visible, dialogs, checker, () => Start);
                service.Configure(true, UpdateInterval.Weekly);
                Assert.Equal(0, dialogs.Prompts);
                if (manual) await checker.Request(true);
                visible = true;
                await service.TickAsync();
                await service.TickAsync();
                Assert.Equal(expected, dialogs.Prompts);
            }
        }

        private sealed class Dialogs : IDialogService
        {
            public int Prompts { get; private set; }
            public void ShowInfo(string message) { }
            public void ShowWarning(string message) { }
            public bool Confirm(string message) { throw new NotSupportedException(); }
            public bool Confirm(string message, string confirmText, bool destructive)
            {
                Prompts++;
                return false;
            }
        }
    }
}
