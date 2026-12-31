using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace EverDefault.Ipc
{
    /// <summary>Length-prefixed (Int32 LE) UTF-8 JSON framing for pipe streams.</summary>
    internal static class PipeFraming
    {
        /// <summary>Upper bound for one message; guards against a corrupt or hostile header.</summary>
        public const int MaxFrameLength = IpcProtocol.MaxFrameBytes;

        private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore
        };

        public static string Serialize(object value)
        {
            return JsonConvert.SerializeObject(value, Settings);
        }

        public static T Deserialize<T>(string json)
        {
            return JsonConvert.DeserializeObject<T>(json, Settings);
        }

        // Measure the completed envelope, including JSON escaping, before writing
        // its header. A request which cannot fit should not look like a broken pipe.
        internal static string SerializeResponse(IpcResponse response, int maxBytes = MaxFrameLength)
        {
            var json = Serialize(response);
            // Each UTF-16 code unit needs at most three UTF-8 bytes.
            if (json.Length <= maxBytes / 3 || Encoding.UTF8.GetByteCount(json) <= maxBytes)
                return json;
            return Serialize(IpcResponse.Fail("后台响应过大，请缩小请求范围。查询冲突明细可使用分页。"));
        }

        public static void Write(Stream stream, string json)
        {
            var payload = Encoding.UTF8.GetBytes(json ?? string.Empty);
            if (payload.Length > MaxFrameLength)
                throw new InvalidDataException("frame too large: " + payload.Length);

            var length = BitConverter.GetBytes(payload.Length);
            stream.Write(length, 0, 4);
            stream.Write(payload, 0, payload.Length);
            stream.Flush();
        }

        public static string Read(Stream stream)
        {
            var header = ReadExactly(stream, 4, true);
            if (header == null)
                return null;

            var length = BitConverter.ToInt32(header, 0);
            if (length < 0)
                throw new InvalidDataException("negative frame length: " + length);
            if (length == 0)
                return string.Empty;
            if (length > MaxFrameLength)
                throw new InvalidDataException("frame too large: " + length);

            var payload = ReadExactly(stream, length, false);
            return Encoding.UTF8.GetString(payload);
        }

        private static byte[] ReadExactly(Stream stream, int count, bool allowEofAtStart)
        {
            var buffer = new byte[count];
            var offset = 0;

            while (offset < count)
            {
                var read = stream.Read(buffer, offset, count - offset);
                if (read <= 0)
                {
                    if (offset == 0 && allowEofAtStart)
                        return null;

                    throw new EndOfStreamException("pipe closed mid-frame");
                }

                offset += read;
            }

            return buffer;
        }
    }
}
