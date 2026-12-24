using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Core.Os;
using EverDefault.Registry.UserChoice;
using Newtonsoft.Json;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class UserChoiceGoldenVectorTests
    {
        private sealed class GoldenVectorFile
        {
            public int SchemaVersion { get; set; }

            public List<GoldenVector> Vectors { get; set; }

            public List<GoldenVector> KnownUnsupportedVectors { get; set; }
        }

        private sealed class GoldenVector
        {
            public string Id { get; set; }
            public string WindowsFamily { get; set; }
            public string WindowsProductName { get; set; }
            public string WindowsDisplayVersion { get; set; }
            public string WindowsBuild { get; set; }
            public string CapturedAtUtc { get; set; }
            public string TimeZoneId { get; set; }
            public string Source { get; set; }
            public string Kind { get; set; }
            public string Target { get; set; }
            public string Sid { get; set; }
            public string ProgId { get; set; }
            public long LastWriteTimeUtc { get; set; }
            public string LastWriteTimeLocal { get; set; }
            public string ExpectedHash { get; set; }
            public string Notes { get; set; }
            public bool Supported { get; set; }
        }

        private static GoldenVectorFile Load()
        {
            var path = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "TestData",
                "UserChoiceGoldenVectors.json");
            Assert.True(File.Exists(path), "Golden vector file not found: " + path);
            return JsonConvert.DeserializeObject<GoldenVectorFile>(File.ReadAllText(path));
        }

        [Fact]
        public void SupportedVectors_HaveRequiredMetadataAndCoverage()
        {
            var file = Load();

            Assert.Equal(1, file.SchemaVersion);
            Assert.NotNull(file.Vectors);
            Assert.NotEmpty(file.Vectors);

            // One or more independently captured vectors for each supported UserChoice-hash
            // Windows family (OsInfo.RequiresUserChoiceHash == true for Win10 and Win11).
            Assert.Contains(file.Vectors, v => v.WindowsFamily == "Win10");
            Assert.Contains(file.Vectors, v => v.WindowsFamily == "Win11");

            foreach (var vector in file.Vectors)
            {
                Assert.False(string.IsNullOrWhiteSpace(vector.Id));
                Assert.False(string.IsNullOrWhiteSpace(vector.WindowsProductName));
                Assert.False(string.IsNullOrWhiteSpace(vector.WindowsBuild));
                Assert.False(string.IsNullOrWhiteSpace(vector.CapturedAtUtc));
                Assert.False(string.IsNullOrWhiteSpace(vector.TimeZoneId));
                Assert.False(string.IsNullOrWhiteSpace(vector.Source));
                Assert.False(string.IsNullOrWhiteSpace(vector.Kind));
                Assert.False(string.IsNullOrWhiteSpace(vector.Target));
                Assert.False(string.IsNullOrWhiteSpace(vector.Sid));
                Assert.False(string.IsNullOrWhiteSpace(vector.ProgId));
                Assert.False(string.IsNullOrWhiteSpace(vector.ExpectedHash));
                Assert.True(vector.LastWriteTimeUtc > 0);
                Assert.True(vector.Supported);

                var buildNumber = int.Parse(vector.WindowsBuild.Split('.')[0]);
                var detectedFamily = new OsInfo(10, 0, buildNumber, vector.WindowsProductName).Family;
                Assert.Equal(
                    vector.WindowsFamily == "Win11" ? OsFamily.Win11 : OsFamily.Win10,
                    detectedFamily);
            }

            Assert.Equal(file.Vectors.Count, file.Vectors.Select(v => v.Id).Distinct().Count());
            Assert.Contains(file.Vectors, v => v.Kind == "FileExtension");
            Assert.Contains(file.Vectors, v => v.Kind == "UrlProtocol");
            Assert.True(file.Vectors.Select(v => v.ProgId).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 5);
            Assert.True(file.Vectors.Select(v => v.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 8);

            // Timestamp boundary vectors (whole-minute and near next-minute captures).
            Assert.Contains(file.Vectors, v => v.LastWriteTimeLocal != null
                && v.LastWriteTimeLocal.IndexOf(":00.000", StringComparison.Ordinal) >= 0);
            Assert.Contains(file.Vectors, v => v.Notes != null
                && v.Notes.IndexOf("minute boundary", StringComparison.OrdinalIgnoreCase) >= 0);

            // Multiple builds recorded, not just one anonymous OS.
            Assert.True(file.Vectors.Select(v => v.WindowsBuild).Distinct().Count() >= 2);
        }

        [Fact]
        public void AllSupportedGoldenVectors_MatchImplementation()
        {
            var file = Load();
            var failures = new List<string>();

            foreach (var vector in file.Vectors)
            {
                var computed = UserChoiceHashAlgorithm.Compute(
                    vector.Target,
                    vector.Sid,
                    vector.ProgId,
                    vector.LastWriteTimeUtc);

                if (!string.Equals(computed, vector.ExpectedHash, StringComparison.Ordinal))
                {
                    failures.Add(
                        vector.Id + " (" + vector.WindowsProductName + " build " + vector.WindowsBuild
                        + ", " + vector.Target + " -> " + vector.ProgId + "): expected "
                        + vector.ExpectedHash + ", computed " + computed);
                }
            }

            Assert.True(failures.Count == 0,
                "UserChoice hash no longer matches Windows-generated golden vectors:\n"
                + string.Join("\n", failures));
        }

        [Fact]
        public void Windows81Captures_AreDocumentedAsUnsupported()
        {
            var file = Load();

            Assert.NotNull(file.KnownUnsupportedVectors);
            Assert.NotEmpty(file.KnownUnsupportedVectors);
            Assert.All(file.KnownUnsupportedVectors, v =>
            {
                Assert.Equal("Win8", v.WindowsFamily);
                Assert.StartsWith("9600", v.WindowsBuild);
                Assert.False(v.Supported);
            });

            var os81 = new OsInfo(6, 3, 9600, "Windows 8.1 Enterprise");
            Assert.Equal(OsFamily.Win8, os81.Family);
            Assert.False(os81.RequiresUserChoiceHash);

            // The Win8.1 UserChoice hash is a different algorithm; keeping this assertion
            // ensures the unsupported captures are not accidentally presented as compatible.
            var sample = file.KnownUnsupportedVectors[0];
            var computed = UserChoiceHashAlgorithm.Compute(
                sample.Target, sample.Sid, sample.ProgId, sample.LastWriteTimeUtc);
            Assert.NotEqual(sample.ExpectedHash, computed);
        }

        [Fact]
        public void RequiresUserChoiceHash_MatchesSupportedGoldenFamilies()
        {
            Assert.True(new OsInfo(10, 0, 19045, "Windows 10").RequiresUserChoiceHash);
            Assert.True(new OsInfo(10, 0, 26300, "Windows 11").RequiresUserChoiceHash);
            Assert.False(new OsInfo(6, 1, 7601, "Windows 7").RequiresUserChoiceHash);
            Assert.False(new OsInfo(6, 3, 9600, "Windows 8.1").RequiresUserChoiceHash);
        }
    }
}
