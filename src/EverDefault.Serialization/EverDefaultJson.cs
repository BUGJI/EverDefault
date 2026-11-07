using Newtonsoft.Json;

namespace EverDefault.Serialization
{
    /// <summary>
    /// Single factory for the polymorphic (de)serialization settings used by rule files and
    /// the IPC rule codec, so the binder and type-name policy cannot drift apart.
    /// </summary>
    public static class EverDefaultJson
    {
        public static JsonSerializerSettings Create(
            Formatting formatting = Formatting.None,
            DateParseHandling dateParseHandling = DateParseHandling.DateTime)
        {
            return new JsonSerializerSettings
            {
                TypeNameHandling = TypeNameHandling.Objects,
                NullValueHandling = NullValueHandling.Ignore,
                DateParseHandling = dateParseHandling,
                Formatting = formatting,
                ContractResolver = new DictionaryTypeNameResolver(),
                SerializationBinder = new SafeSerializationBinder()
            };
        }
    }
}
