using System;
using System.IO;
using System.Text;
using EverDefault.Ipc;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class PipeFramingTests
    {
        [Fact]
        public void WriteThenRead_RoundTripsJson()
        {
            using (var stream = new MemoryStream())
            {
                PipeFraming.Write(stream, "{\"a\":1}");
                stream.Position = 0;

                Assert.Equal("{\"a\":1}", PipeFraming.Read(stream));
            }
        }

        [Fact]
        public void SerializeDeserialize_RoundTripsRequest()
        {
            var request = new IpcRequest { Command = "ping", Payload = "value" };

            var json = PipeFraming.Serialize(request);
            var back = PipeFraming.Deserialize<IpcRequest>(json);

            Assert.Equal("ping", back.Command);
            Assert.Equal("value", back.Payload);
        }

        [Fact]
        public void Read_EmptyStreamReturnsNull()
        {
            using (var stream = new MemoryStream())
                Assert.Null(PipeFraming.Read(stream));
        }

        [Fact]
        public void Read_ZeroLengthFrameReturnsEmptyString()
        {
            using (var stream = new MemoryStream(new byte[4]))
                Assert.Equal(string.Empty, PipeFraming.Read(stream));
        }

        [Fact]
        public void Read_NegativeLengthThrows()
        {
            using (var stream = new MemoryStream(BitConverter.GetBytes(-1)))
                Assert.Throws<InvalidDataException>(() => PipeFraming.Read(stream));
        }

        [Fact]
        public void Read_OversizedLengthThrows()
        {
            using (var stream = new MemoryStream(
                BitConverter.GetBytes(PipeFraming.MaxFrameLength + 1)))
                Assert.Throws<InvalidDataException>(() => PipeFraming.Read(stream));
        }

        [Fact]
        public void Read_TruncatedHeaderThrows()
        {
            using (var stream = new MemoryStream(new byte[] { 1, 2 }))
                Assert.Throws<EndOfStreamException>(() => PipeFraming.Read(stream));
        }

        [Fact]
        public void Read_TruncatedPayloadThrows()
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(10);
                writer.Write(Encoding.UTF8.GetBytes("abc"));
                stream.Position = 0;

                Assert.Throws<EndOfStreamException>(() => PipeFraming.Read(stream));
            }
        }
    }
}
