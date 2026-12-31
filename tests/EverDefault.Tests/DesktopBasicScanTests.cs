using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EverDefault.App;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopBasicScanTests
    {
        private static TaskCompletionSource<int> Pending() =>
            new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ReplacedSelectionIgnoresLateResultAndCannotUnlockNewerRequest(bool failFirst)
        {
            var state = new BasicScanState();
            var older = Pending();
            var newer = Pending();
            var busy = new List<bool>();
            var published = new List<int>();
            var errors = new List<Exception>();
            state.Formats.BusyChanged += busy.Add;
            var oldTask = state.Formats.RunAsync(() => older.Task, published.Add, errors.Add);
            state.Formats.Cancel();
            var newTask = state.Formats.RunAsync(() => newer.Task, published.Add, errors.Add);
            if (failFirst) older.SetException(new InvalidOperationException("old selection"));
            else older.SetResult(1);
            await oldTask;
            Assert.True(state.Formats.Busy);
            Assert.Empty(errors);
            Assert.Empty(published);
            newer.SetResult(2);
            await newTask;
            Assert.Equal(new[] { 2 }, published);
            Assert.Equal(new[] { true, false, true, false }, busy);
        }

        [Fact]
        public async Task DraftChangeOrUnloadInvalidatesAllPendingWorkEvenAfterAReplacementFinishes()
        {
            var scans = new BasicScanState();
            var initial = scans.Context;
            var pending = Pending();
            var results = new List<int>();
            var errors = new List<Exception>();
            var old = new[]
            {
                scans.Applications.RunAsync(() => pending.Task, results.Add, errors.Add),
                scans.Formats.RunAsync(() => pending.Task, results.Add, errors.Add),
                scans.Namespaces.RunAsync(() => pending.Task, results.Add, errors.Add)
            };
            scans.Reset();
            Assert.NotSame(initial, scans.Context);
            Assert.False(scans.Applications.Busy);
            Assert.False(scans.Formats.Busy);
            Assert.False(scans.Namespaces.Busy);
            await scans.Namespaces.RunAsync(() => Task.FromResult(7), results.Add, errors.Add);
            pending.SetResult(1);
            await Task.WhenAll(old);
            Assert.Equal(new[] { 7 }, results);
            Assert.Empty(errors);
        }

        [Fact]
        public async Task RepeatedScanStartsOnceAndARealFailureAllowsRetry()
        {
            var request = new BasicScanRequest();
            var pending = Pending();
            var calls = 0;
            var published = new List<int>();
            var errors = new List<Exception>();
            Task<int> Scan() { calls++; return pending.Task; }
            var running = request.RunAsync(Scan, published.Add, errors.Add);
            for (var i = 0; i < 100; i++)
                await request.RunAsync(Scan, published.Add, errors.Add);
            Assert.Equal(1, calls);
            pending.SetException(new InvalidOperationException("failed"));
            await running;
            Assert.Equal("failed", Assert.Single(errors).Message);
            Assert.Empty(published);
            Assert.False(request.Busy);
            pending = Pending();
            pending.SetResult(3);
            await request.RunAsync(Scan, published.Add, errors.Add);
            Assert.Equal(2, calls);
            Assert.Equal(3, Assert.Single(published));
            Assert.False(request.Busy);
        }

        [Fact]
        public async Task SynchronousFailureAndMalformedResultsBothReleaseTheButton()
        {
            var request = new BasicScanRequest();
            var errors = new List<Exception>();
            await request.RunAsync<int>(() => throw new Exception("start"), _ => { }, errors.Add);
            Assert.False(request.Busy);
            await request.RunAsync(() => Task.FromResult(1), _ => throw new Exception("parse"), errors.Add);
            Assert.False(request.Busy);
            Assert.Equal(2, errors.Count);
            Assert.Equal("start", errors[0].Message);
            Assert.Equal("parse", errors[1].Message);
        }

        [Fact]
        public void CatalogRebindPreservesManualAppsWithoutChangingSharedListOrGuessingByName()
        {
            var known = new AppInfo { DisplayName = "Editor", ExePath = @"synthetic\editor.exe" };
            var manual = new AppInfo { DisplayName = "Editor", ExePath = @"other\editor.exe" };
            var pathless = new AppInfo { DisplayName = "Draft" };
            var installed = new List<AppInfo> { known };
            var merged = BasicScanState.MergeApplications(installed, new[]
            {
                new AppInfo { DisplayName = "Local", ExePath = @"SYNTHETIC\EDITOR.EXE" }, manual, pathless
            });
            Assert.Single(installed);
            Assert.Equal(new[] { known, manual, pathless }, merged);
            Assert.Null(AppTargetDraft.Selection(merged, null, "Editor"));
            Assert.Same(manual, AppTargetDraft.Selection(merged, manual, "Editor"));
        }

        [Fact]
        public void ProtectedAndUnknownScopeEntriesCannotBeSelected()
        {
            foreach (var risk in new[] { NameSpaceRiskLevel.Protected, (NameSpaceRiskLevel)999 })
            {
                var row = new NameSpaceOption(new NameSpaceScanEntry { Risk = risk });
                row.IsSelected = true;
                Assert.False(row.IsSelected);
                Assert.False(row.CanRemove);
            }
        }

        [Fact]
        public void CompleteMappingsSkipFallbackAndPreserveSelectionOrder()
        {
            var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                { { ".a", "A" }, { ".B", "B" } };
            var selection = new BasicFormatSelection(new[] { ".b", ".a" }, mappings,
                () => throw new InvalidOperationException("unnecessary lookup"));
            Assert.Equal(new[] { ".b", ".a" }, selection.Covered);
            Assert.Equal("B", selection.Supported[".B"]);
            Assert.Empty(selection.Missing);
            Assert.Null(selection.Fallback);
        }

        [Theory]
        [InlineData(null, 2)]
        [InlineData("   ", 2)]
        [InlineData("App", 0)]
        public void MissingOrBlankMappingsOnlyLookupFallbackOnce(string fallback, int missing)
        {
            var calls = 0;
            var selection = new BasicFormatSelection(new[] { ".a", ".b", ".c" },
                new Dictionary<string, string> { { ".a", " " }, { ".b", "B" } },
                () => { calls++; return fallback; });
            Assert.Equal(1, calls);
            Assert.Equal(missing, selection.Missing.Count);
            Assert.Equal(3 - missing, selection.Supported.Count);
            Assert.Equal("B", selection.Supported[".b"]);
        }
    }
}
