using System;
using EverDefault.Registry.UserChoice;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class UserChoiceHashTests
    {
        private const string Sid = "S-1-5-21-1111111111-2222222222-3333333333-1001";
        private const string ProgId = "AcroExch.Document.DC";

        private static long SampleFileTime()
        {
            return new DateTime(2024, 1, 2, 3, 4, 0, DateTimeKind.Utc).ToFileTimeUtc();
        }

        [Fact]
        public void Compute_IsDeterministic()
        {
            var first = UserChoiceHashAlgorithm.Compute(".pdf", Sid, ProgId, SampleFileTime());
            var second = UserChoiceHashAlgorithm.Compute(".pdf", Sid, ProgId, SampleFileTime());

            Assert.Equal(first, second);
        }

        [Fact]
        public void Compute_ReturnsBase64OfEightBytes()
        {
            var hash = UserChoiceHashAlgorithm.Compute(".pdf", Sid, ProgId, SampleFileTime());

            Assert.False(string.IsNullOrEmpty(hash));
            Assert.Equal(8, Convert.FromBase64String(hash).Length);
        }

        [Fact]
        public void Compute_LowercasesInputs()
        {
            var lower = UserChoiceHashAlgorithm.Compute(".pdf", Sid, ProgId, SampleFileTime());
            var upper = UserChoiceHashAlgorithm.Compute(".PDF", Sid, ProgId.ToUpperInvariant(), SampleFileTime());

            Assert.Equal(lower, upper);
        }

        [Fact]
        public void Compute_DifferentProgIdProducesDifferentHash()
        {
            var first = UserChoiceHashAlgorithm.Compute(".pdf", Sid, "AcroExch.Document.DC", SampleFileTime());
            var second = UserChoiceHashAlgorithm.Compute(".pdf", Sid, "SumatraPDF.pdf", SampleFileTime());

            Assert.NotEqual(first, second);
        }

        [Fact]
        public void FormatWriteTime_IsSixteenHexChars()
        {
            var formatted = UserChoiceHashAlgorithm.FormatWriteTime(SampleFileTime());

            Assert.Equal(16, formatted.Length);
            foreach (var c in formatted)
            {
                Assert.True(Uri.IsHexDigit(c), "Unexpected character: " + c);
            }
        }
    }
}
