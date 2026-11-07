using System.Collections.Generic;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using EverDefault.Serialization;
using Newtonsoft.Json;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class SerializationContractTests
    {
        [Fact]
        public void Binder_AllowsEverDefaultTypes()
        {
            var type = typeof(DefaultAppRule);
            var binder = new SafeSerializationBinder();

            var resolved = binder.BindToType(type.Assembly.GetName().Name, type.FullName);

            Assert.Equal(type, resolved);
        }

        [Fact]
        public void Binder_RejectsForeignTypes()
        {
            var binder = new SafeSerializationBinder();

            Assert.Throws<JsonSerializationException>(
                () => binder.BindToType("mscorlib", "System.IO.FileInfo"));
        }

        [Fact]
        public void Binder_UnknownTypeReturnsNull()
        {
            var binder = new SafeSerializationBinder();

            Assert.Null(binder.BindToType("EverDefault.Core", "EverDefault.Core.Model.DoesNotExist"));
        }

        [Fact]
        public void RuleCodec_RoundTripsPolymorphicRules()
        {
            var rule = new DefaultAppRule
            {
                Name = "PDF",
                Extensions = new List<string> { ".pdf" },
                ProgId = "AcroExch.Document.DC",
                Protocols = new List<string> { "mailto" },
                ProtocolProgId = "Outlook.Url.mailto"
            };

            var json = RuleCodec.Serialize(rule);
            var back = RuleCodec.Deserialize(json);

            var typed = Assert.IsType<DefaultAppRule>(back);
            Assert.Equal(rule.Id, typed.Id);
            Assert.Equal("AcroExch.Document.DC", typed.ProgId);
            Assert.Equal("Outlook.Url.mailto", typed.ProtocolProgId);
            Assert.Contains(".pdf", typed.Extensions);
        }

        [Fact]
        public void RuleCodec_RoundTripsHeterogeneousList()
        {
            var rules = new List<RuleBase>
            {
                new DefaultAppRule { Name = "a", Extensions = new List<string> { ".pdf" }, ProgId = "A" },
                new CustomRegistryRule { Name = "b", ValueName = "V", ExpectedData = "1" },
                new NameSpaceRule { Name = "c", PathPatterns = new List<string> { "HKCU\\X" } }
            };

            var json = RuleCodec.SerializeList(rules);
            var back = RuleCodec.DeserializeList(json);

            Assert.Equal(3, back.Count);
            Assert.IsType<DefaultAppRule>(back[0]);
            Assert.IsType<CustomRegistryRule>(back[1]);
            Assert.IsType<NameSpaceRule>(back[2]);
        }
    }
}
