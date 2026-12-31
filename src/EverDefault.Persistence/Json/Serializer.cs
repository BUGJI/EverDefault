using EverDefault.Serialization;
using Newtonsoft.Json;

namespace EverDefault.Persistence.Json
{
    internal static class Serializer
    {
        public static readonly JsonSerializerSettings Settings = Create();

        private static JsonSerializerSettings Create()
        {
            var settings = EverDefaultJson.Create(Formatting.Indented, DateParseHandling.DateTime);
            // All persisted times are UTC. Offset timestamps from older imports
            // must not become local-clock ticks in comparisons with DateTime.UtcNow.
            settings.DateTimeZoneHandling = DateTimeZoneHandling.Utc;
            return settings;
        }
    }
}
