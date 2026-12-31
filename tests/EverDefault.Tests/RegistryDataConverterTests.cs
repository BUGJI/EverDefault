using System;
using System.Globalization;
using EverDefault.Registry.Access;
using Microsoft.Win32;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class RegistryDataConverterTests
    {
        [Theory]
        [InlineData(RegistryValueKind.String)]
        [InlineData(RegistryValueKind.ExpandString)]
        [InlineData(RegistryValueKind.DWord)]
        [InlineData(RegistryValueKind.QWord)]
        [InlineData(RegistryValueKind.MultiString)]
        [InlineData(RegistryValueKind.Binary)]
        public void Encode_NullValueReturnsNull(RegistryValueKind kind)
        {
            Assert.Null(RegistryDataConverter.Encode(null, kind));
        }

        [Theory]
        [InlineData("hello", RegistryValueKind.String)]
        [InlineData("", RegistryValueKind.String)]
        [InlineData("%WINDIR%\\System32", RegistryValueKind.ExpandString)]
        public void StringKinds_RoundTripAsText(string value, RegistryValueKind kind)
        {
            var encoded = RegistryDataConverter.Encode(value, kind);

            Assert.Equal(value, encoded);
            Assert.Equal(value, RegistryDataConverter.Decode(encoded, kind));
        }

        [Fact]
        public void StringKinds_TreatNullDecodedDataAsEmptyString()
        {
            Assert.Equal(string.Empty, RegistryDataConverter.Decode(null, RegistryValueKind.String));
            Assert.Equal(string.Empty, RegistryDataConverter.Decode(null, RegistryValueKind.ExpandString));
        }

        [Theory]
        [InlineData(0, "0")]
        [InlineData(1, "1")]
        [InlineData(-1, "-1")]
        [InlineData(int.MaxValue, "2147483647")]
        [InlineData(int.MinValue, "-2147483648")]
        public void DWord_RoundTripsWithinInt32Range(int value, string encodedText)
        {
            var encoded = RegistryDataConverter.Encode(value, RegistryValueKind.DWord);

            Assert.Equal(encodedText, encoded);
            Assert.Equal(value, RegistryDataConverter.Decode(encoded, RegistryValueKind.DWord));
        }

        [Theory]
        [InlineData(0L, "0")]
        [InlineData(-1L, "-1")]
        [InlineData(4294967296L, "4294967296")]
        [InlineData(long.MaxValue, "9223372036854775807")]
        [InlineData(long.MinValue, "-9223372036854775808")]
        public void QWord_RoundTripsWithinInt64Range(long value, string encodedText)
        {
            var encoded = RegistryDataConverter.Encode(value, RegistryValueKind.QWord);

            Assert.Equal(encodedText, encoded);
            Assert.Equal(value, RegistryDataConverter.Decode(encoded, RegistryValueKind.QWord));
        }

        [Fact]
        public void NumericKinds_DecodeNullAsZero()
        {
            Assert.Equal(0, RegistryDataConverter.Decode(null, RegistryValueKind.DWord));
            Assert.Equal(0L, RegistryDataConverter.Decode(null, RegistryValueKind.QWord));
        }

        [Theory]
        [InlineData("")]
        [InlineData("not-a-number")]
        [InlineData("1.5")]
        public void DWord_DecodeRejectsInvalidText(string data)
        {
            Assert.Throws<FormatException>(() => RegistryDataConverter.Decode(data, RegistryValueKind.DWord));
        }

        [Fact]
        public void DWord_DecodeRejectsOutOfRangeText()
        {
            Assert.Throws<OverflowException>(() =>
                RegistryDataConverter.Decode("2147483648", RegistryValueKind.DWord));
        }

        [Theory]
        [InlineData("")]
        [InlineData("not-a-number")]
        [InlineData("1.5")]
        public void QWord_DecodeRejectsInvalidText(string data)
        {
            Assert.Throws<FormatException>(() => RegistryDataConverter.Decode(data, RegistryValueKind.QWord));
        }

        [Fact]
        public void QWord_DecodeRejectsOutOfRangeText()
        {
            Assert.Throws<OverflowException>(() =>
                RegistryDataConverter.Decode("9223372036854775808", RegistryValueKind.QWord));
        }

        [Fact]
        public void NumericEncode_UsesInvariantCulture()
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
                culture.NumberFormat.NegativeSign = "~";
                CultureInfo.CurrentCulture = culture;

                Assert.Equal("-42", RegistryDataConverter.Encode(-42, RegistryValueKind.DWord));
                Assert.Equal("-42", RegistryDataConverter.Encode(-42L, RegistryValueKind.QWord));
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        [Fact]
        public void MultiString_JoinAndSplitRoundTrip()
        {
            var value = new[] { "alpha", "beta", "gamma" };

            var encoded = RegistryDataConverter.Encode(value, RegistryValueKind.MultiString);

            Assert.Equal("alpha\nbeta\ngamma", encoded);
            Assert.Equal(value, RegistryDataConverter.Decode(encoded, RegistryValueKind.MultiString));
        }

        [Fact]
        public void MultiString_EmptyElementsArePreserved()
        {
            var value = new[] { "a", "", "b" };

            var encoded = RegistryDataConverter.Encode(value, RegistryValueKind.MultiString);

            Assert.Equal("a\n\nb", encoded);
            Assert.Equal(value, RegistryDataConverter.Decode(encoded, RegistryValueKind.MultiString));
        }

        [Fact]
        public void MultiString_NullDecodesAsEmptyArray()
        {
            Assert.Equal(new string[0], RegistryDataConverter.Decode(null, RegistryValueKind.MultiString));
        }

        [Theory]
        [InlineData(new byte[] { 1, 2, 3, 255 }, "AQID/w==")]
        [InlineData(new byte[0], "")]
        public void Binary_RoundTripsBase64(byte[] value, string expected)
        {
            var encoded = RegistryDataConverter.Encode(value, RegistryValueKind.Binary);

            Assert.Equal(expected, encoded);
            Assert.Equal(value, RegistryDataConverter.Decode(encoded, RegistryValueKind.Binary));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Binary_NullOrEmptyDecodesAsEmptyArray(string data)
        {
            Assert.Equal(new byte[0], RegistryDataConverter.Decode(data, RegistryValueKind.Binary));
        }

        [Theory]
        [InlineData("not base64!")]
        [InlineData("AQIDB")]
        public void Binary_DecodeRejectsInvalidInput(string data)
        {
            Assert.Throws<FormatException>(() => RegistryDataConverter.Decode(data, RegistryValueKind.Binary));
        }

        [Theory]
        [InlineData(null, RegistryValueKind.String)]
        [InlineData("", RegistryValueKind.String)]
        [InlineData("DWord", RegistryValueKind.DWord)]
        [InlineData("qword", RegistryValueKind.QWord)]
        [InlineData("MULTISTRING", RegistryValueKind.MultiString)]
        [InlineData("ExpandString", RegistryValueKind.ExpandString)]
        [InlineData("Binary", RegistryValueKind.Binary)]
        [InlineData("None", RegistryValueKind.None)]
        [InlineData("Unknown", RegistryValueKind.Unknown)]
        [InlineData("not-a-kind", RegistryValueKind.String)]
        public void ParseKind_ParsesNamesOrFallsBackToString(string input, RegistryValueKind expected)
        {
            Assert.Equal(expected, RegistryDataConverter.ParseKind(input));
        }

        [Fact]
        public void ParseKind_AcceptsNumericEnumText()
        {
            Assert.Equal((RegistryValueKind)42, RegistryDataConverter.ParseKind("42"));
        }

        [Fact]
        public void UnsupportedKind_FallsBackToPlainText()
        {
            const RegistryValueKind unsupported = RegistryValueKind.None;

            Assert.Equal("abc", RegistryDataConverter.Encode("abc", unsupported));
            Assert.Equal("abc", RegistryDataConverter.Decode("abc", unsupported));
            Assert.Null(RegistryDataConverter.Decode(null, unsupported));
        }
    }
}
