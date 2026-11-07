using EverDefault.Serialization;
using Newtonsoft.Json;

namespace EverDefault.Persistence.Json
{
    internal static class Serializer
    {
        public static readonly JsonSerializerSettings Settings = Create();

        private static JsonSerializerSettings Create()
        {
            return EverDefaultJson.Create(Formatting.Indented, DateParseHandling.DateTime);
        }
    }
}
